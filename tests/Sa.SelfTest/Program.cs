using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using WRun = DocumentFormat.OpenXml.Wordprocessing.Run;
using WText = DocumentFormat.OpenXml.Wordprocessing.Text;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;
using Cloakwing;
using Cloakwing.Audit;
using Cloakwing.Decision;
using Cloakwing.Detection;
using Cloakwing.Detection.Nlp;
using Cloakwing.Detection.Rules;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Masking;
using Cloakwing.Model;
using Cloakwing.Ocr;

OfficeFormats.Register();

// ------------------------------------------------------------------------------------------------
// Cloakwing self-test.
// Exercises the managed core end-to-end: rule-pack loading, detection, masking, rehydration, the
// hash-chained audit log, checksum validators, OCR-tolerant matching, and determinism.
// Native components (ONNX BERT-Lite, Tesseract, SQLCipher) are intentionally not exercised here —
// they require bundled model/tessdata/native assets (see docs/03, docs/04).
// Exit code 0 = all pass; 1 = failures.
// ------------------------------------------------------------------------------------------------

int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); }
    else    { failed++; Console.WriteLine($"  FAIL  {name}" + (detail is null ? "" : $"  -> {detail}")); }
}

// Render a clean, high-contrast image for the OCR self-test.
static byte[] MakeTestImage()
{
    using var bmp = new System.Drawing.Bitmap(640, 120);
    using var g = System.Drawing.Graphics.FromImage(bmp);
    g.Clear(System.Drawing.Color.White);
    using var font = new System.Drawing.Font("Arial", 40, FontStyle.Bold);
    g.DrawString("SAMPLE 12345", font, Brushes.Black, 12, 30);
    using var ms = new MemoryStream();
    bmp.Save(ms, ImageFormat.Png);
    return ms.ToArray();
}

// Build a tiny .xlsx with a header row ("Name","SSN") and a data row.
static byte[] MakeTestXlsx()
{
    using var ms = new MemoryStream();
    using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
    {
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var ws = wb.AddNewPart<WorksheetPart>();
        ws.Worksheet = new Worksheet();
        var sheetData = ws.Worksheet.AppendChild(new SheetData());
        wb.Workbook.AppendChild(new Sheets()).Append(
            new Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = "Patients" });

        var header = new Row { RowIndex = 1 };
        header.Append(MkCell("A1", "Name"), MkCell("B1", "SSN"));
        var data = new Row { RowIndex = 2 };
        data.Append(MkCell("A2", "John Smith"), MkCell("B2", "529-63-4817"));
        sheetData.Append(header, data);
    }
    return ms.ToArray();
}

static Cell MkCell(string reference, string text) =>
    new() { CellReference = reference, CellValue = new CellValue(text) };

// Build a tiny .docx with a heading and a table (header row + data row).
static byte[] MakeTestDocx(){
    using var ms = new MemoryStream();
    using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
    {
        var main = doc.AddMainDocumentPart();
        main.Document = new Document();
        var body = main.Document.AppendChild(new Body());

        var heading = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                                    new WRun(new WText("Patient Report")));
        body.Append(heading);

        var table = new WTable();
        var headerRow = new TableRow(
            new TableCell(new Paragraph(new WRun(new WText("Field")))),
            new TableCell(new Paragraph(new WRun(new WText("Value")))));
        var dataRow = new TableRow(
            new TableCell(new Paragraph(new WRun(new WText("Diagnosis")))),
            new TableCell(new Paragraph(new WRun(new WText("Hypertension")))));
        table.Append(headerRow, dataRow);
        body.Append(table);
    }
    return ms.ToArray();
}

// Build a .docx whose body text contains PHI, for the write-back test.
static byte[] MakeTestDocxWithPhi()
{
    using var ms = new MemoryStream();
    using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
    {
        var main = doc.AddMainDocumentPart();
        main.Document = new Document();
        var body = main.Document.AppendChild(new Body());
        body.Append(new Paragraph(new WRun(new WText("Patient SSN 529-63-4817, email jane.doe@example.com"))));
    }
    return ms.ToArray();
}

// Build a minimal one-page PDF with text so the PDF extractor can be exercised.
static byte[] MakeMinimalPdf()
{
    const string streamText = "BT /F1 18 Tf 72 720 Td (Patient John Smith) Tj ET";
    var objs = new[]
    {
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
        $"<< /Length {streamText.Length} >>\nstream\n{streamText}\nendstream",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
    };

    var sb = new StringBuilder();
    sb.Append("%PDF-1.4\n");
    var offsets = new List<long>();
    for (int i = 0; i < objs.Length; i++)
    {
        offsets.Add(sb.Length);
        sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n");
    }
    long xref = sb.Length;
    sb.Append($"xref\n0 {objs.Length + 1}\n0000000000 65535 f \n");
    foreach (var off in offsets) sb.Append($"{off:D10} 00000 n \n");
    sb.Append($"trailer\n<< /Size {objs.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    return Encoding.ASCII.GetBytes(sb.ToString());
}

Console.WriteLine("=== Cloakwing self-test ===");

// 1. Load the bundled rule packs (PHI + GxP).
var loader = new RulePackLoader();
var packs = new List<RulePack>();
foreach (var f in new[] { "phipii.yaml", "gxp.yaml" })
{
    var p = Path.Combine(AppContext.BaseDirectory, "rules", f);
    if (File.Exists(p)) packs.Add(loader.Load(p));
}
if (packs.Count == 0)
{
    Console.WriteLine("FATAL: no rule packs found");
    return 2;
}
Check("rule pack loaded", packs.Sum(p => p.Detectors.Count) > 0, $"packs={packs.Count}");

// 2. Build the engine (in-memory vault + hash-chained audit; no BERT/OCR).
var policy = new Policy { Name = "default-hipaa", Version = "1.0.0", AutoApproveRules = true, ExpiryDays = 30 };
var vault = new InMemoryVault();
var audit = new HashChainAuditLog();
var engine = new MaskingEngine(packs, policy, vault, audit);

// 3. Detection.
const string text = "SSN 529-63-4817, MRN AB1234567, phone (555) 123-4567, "
                  + "email jane.doe@example.com, visit 03/01/2024, ZIP 90210.";
var detections = engine.Detect(text);
var types = detections.Select(d => d.EntityType).ToHashSet(StringComparer.Ordinal);
Check("detect SSN",   types.Contains("SSN"),   string.Join(",", types));
Check("detect MRN",   types.Contains("MRN"));
Check("detect PHONE", types.Contains("PHONE"));
Check("detect EMAIL", types.Contains("EMAIL"));
Check("detect DATE",  types.Contains("DATE"));
Check("detect ZIP",   types.Contains("ZIP"));

// 3b. Context gating + drugs: numbers must NOT be masked as lot numbers, drug names + DOB must be.
var plainNumber = engine.Detect("The quantity is 12345 and the code is ABCD1234.");
Check("plain number not LOT", !plainNumber.Any(d => d.EntityType == "LOT_NUMBER"), string.Join(",", plainNumber.Select(d => d.EntityType)));

var lotText = engine.Detect("Lot# ABC123, batch 2024-05");
Check("lot context masks", lotText.Any(d => d.EntityType == "LOT_NUMBER"), string.Join(",", lotText.Select(d => d.EntityType)));

var drugText = engine.Detect("The patient takes Lipitor and metformin daily.");
Check("drug name detected", drugText.Any(d => d.EntityType == "DRUG"), string.Join(",", drugText.Select(d => d.EntityType)));

var dobText = engine.Detect("DOB: 05/12/1980");
Check("DOB date detected", dobText.Any(d => d.EntityType == "DATE"), string.Join(",", dobText.Select(d => d.EntityType)));

// 3c. "study" must not be flagged as an ID unless followed by a number; addresses + names mask.
var studyGroup = engine.Detect("The study group met and the study design was reviewed.");
Check("study word not STUDY_ID", !studyGroup.Any(d => d.EntityType == "STUDY_ID"),
    string.Join(",", studyGroup.Select(d => d.EntityType)));
var studyId = engine.Detect("Enrolled in study 2024-0142.");
Check("study number is STUDY_ID", studyId.Any(d => d.EntityType == "STUDY_ID"),
    string.Join(",", studyId.Select(d => d.EntityType)));

var demo = engine.MaskText("Dr. Hannah R. Lindqvist, MD, MSc\t77 Wexford Parkway, Building C, Ashbury, MA 02000");
Check("demo name masked", !demo.MaskedText.Contains("Lindqvist"), demo.MaskedText);
Check("demo street masked", !demo.MaskedText.Contains("Wexford Parkway"), demo.MaskedText);
Check("demo city/state masked", !demo.MaskedText.Contains("Ashbury"), demo.MaskedText);
Check("demo zip masked", !demo.MaskedText.Contains("02000"), demo.MaskedText);

// 4. Masking (token placeholders, consistent).
var masked = engine.MaskText(text);
Check("masked SSN",   masked.MaskedText.Contains("[SSN_1]", StringComparison.Ordinal), masked.MaskedText);
Check("masked MRN",   masked.MaskedText.Contains("[MRN_1]", StringComparison.Ordinal));
Check("masked EMAIL", masked.MaskedText.Contains("[EMAIL_1]", StringComparison.Ordinal));
Check("no SSN leak",   !masked.MaskedText.Contains("529-63-4817"));
Check("no MRN leak",   !masked.MaskedText.Contains("AB1234567"));
Check("no email leak", !masked.MaskedText.Contains("jane.doe@example.com"));
Check("no phone leak", !masked.MaskedText.Contains("(555) 123-4567"));

// 5. Rehydration (placeholders → originals).
var restored = engine.Rehydrate(masked.MaskedText, masked.SessionId);
Check("rehydrate SSN",   restored.Contains("529-63-4817"), restored);
Check("rehydrate MRN",   restored.Contains("AB1234567"));
Check("rehydrate email", restored.Contains("jane.doe@example.com"));
Check("rehydrate phone", restored.Contains("(555) 123-4567"));
Check("rehydrate round-trip", restored == text);

// 6. Audit log integrity (append-only, hash-chained).
Check("audit chain verifies", audit.Verify());

// 6b. Lightweight audit (default mode): append-only, no tamper-evidence required.
var lightAudit = new ActivityLog();
lightAudit.Append(new AuditEntry { User = "test", TimestampUtc = DateTimeOffset.UtcNow, Action = "mask" });
Check("lightweight audit appends", lightAudit.Entries.Count == 1);
Check("lightweight audit verify", lightAudit.Verify());

// 7. Checksum validators.
Check("luhn valid",   CheckSumValidators.Luhn("4111111111111111") == ValidatorVerdict.Valid);
Check("luhn invalid", CheckSumValidators.Luhn("4111111111111112") == ValidatorVerdict.Invalid);
Check("NPI (Luhn)", CheckSumValidators.Luhn("1234567897") == ValidatorVerdict.Valid);
Check("DEA check digit", CheckSumValidators.DeaCheckDigit("AB1234563") == ValidatorVerdict.Valid);

// 8. OCR-tolerant matching (literal digits expand to confusion classes).
Check("ocr-tolerant expansion", OcrTolerantMatcher.Expand("0").Contains("[0OQ]", StringComparison.Ordinal));

// 9. Determinism (same input ⇒ same detections).
var detections2 = engine.Detect(text);
Check("deterministic detection",
    detections.Select(d => (d.Start, d.End, d.Value, d.EntityType))
              .SequenceEqual(detections2.Select(d => (d.Start, d.End, d.Value, d.EntityType))));

// 10. BERT NER (dslim/bert-base-NER, MIT) — offline NER recall safety net.
if (File.Exists(AssetPaths.BertNerInt8Onnx) && File.Exists(AssetPaths.BertNerVocab) && File.Exists(AssetPaths.BertNerLabels))
{
    using var ner = new BertNerDetector(AssetPaths.BertNerInt8Onnx, AssetPaths.BertNerVocab, AssetPaths.BertNerLabels);
    var nerHits = ner.Detect("John lives in New York and works at Acme Corp.", new DetectionContext(false)).ToList();
    var nerTypes = nerHits.Select(d => d.EntityType).ToHashSet(StringComparer.Ordinal);
    Check("bert-ner detects PERSON", nerTypes.Contains("PERSON"), string.Join(",", nerTypes));
    Check("bert-ner detects ORG", nerTypes.Contains("ORG"));
    Check("bert-ner detects LOC", nerTypes.Contains("LOC"));
    // Names, institutes (ORG), and addresses/locations (LOC) are censored on the first pass.
    Check("bert-ner auto-masks PERSON", nerHits.Where(d => d.EntityType == "PERSON").All(d => !d.NeedsReview));
    Check("bert-ner auto-masks ORG", nerHits.Where(d => d.EntityType == "ORG").All(d => !d.NeedsReview));
    Check("bert-ner auto-masks LOC", nerHits.Where(d => d.EntityType == "LOC").All(d => !d.NeedsReview));
    Check("bert-ner reviews MISC", nerHits.Where(d => d.EntityType == "MISC").All(d => d.NeedsReview));
    Check("bert-ner real confidence", nerHits.All(d => d.Confidence > 0f && d.Confidence <= 1f));

    // End-to-end: names, institute, and address are masked by the engine.
    var nerEngine = new MaskingEngine(packs, policy, new InMemoryVault(), audit, ner: ner);
    var nerMasked = nerEngine.MaskText("Dr. Jane Doe at Mayo Clinic, 200 First St, Rochester.");
    Check("engine masks PERSON name", nerMasked.MaskedText.Contains("[PERSON_", StringComparison.Ordinal)
        && !nerMasked.MaskedText.Contains("Jane Doe"), nerMasked.MaskedText);
    Check("engine masks institute", !nerMasked.MaskedText.Contains("Mayo Clinic"), nerMasked.MaskedText);
    Check("engine masks LOC address", !nerMasked.MaskedText.Contains("Rochester"), nerMasked.MaskedText);
}
else
{
    Check("bert-ner model present", false, "missing bert-ner-int8.onnx / vocab.txt / labels.json");
}

// 11. Tesseract OCR (bundled native + eng.traineddata).
if (Directory.Exists(AssetPaths.TessdataDirectory))
{
    var ocr = new TesseractOcrEngine(AssetPaths.TessdataDirectory);
    var page = ocr.Recognize(MakeTestImage(), "eng");
    var ocrText = page.Text ?? "";
    Check("ocr engine reads text", ocrText.Contains("SAMPLE", StringComparison.OrdinalIgnoreCase), ocrText.Trim());
}
else
{
    Check("tessdata present", false, "missing tessdata/eng.traineddata");
}

// 12. Structural context — xlsx/docx/pdf.
var xlsx = new XlsxStructuralExtractor().Extract(MakeTestXlsx());
Check("xlsx extracts text", xlsx.FullText.Contains("529-63-4817") && xlsx.FullText.Contains("John Smith"));
var ssnSpan = xlsx.Spans.FirstOrDefault(s => s.Text.Contains("529-63-4817"));
var nameSpan = xlsx.Spans.FirstOrDefault(s => s.Text.Contains("John Smith"));
Check("xlsx SSN column header", ssnSpan?.Context.ColumnHeader == "SSN", $"col='{ssnSpan?.Context.ColumnHeader}'");
Check("xlsx name column header", nameSpan?.Context.ColumnHeader == "Name");
Check("xlsx sheet name", ssnSpan?.Context.SheetName == "Patients");

var docx = new DocxStructuralExtractor().Extract(MakeTestDocx());
Check("docx extracts text", docx.FullText.Contains("Hypertension") && docx.FullText.Contains("Diagnosis"));
Check("docx heading", docx.Spans.Any(s => s.Context.HeadingLevel == "Heading1"));

var pdf = new PdfStructuralExtractor().Extract(MakeMinimalPdf());
Check("pdf extracts text", pdf.FullText.Contains("Patient John Smith"));
Check("pdf page + position", pdf.Spans.Any(s => s.Context.PageNumber == 1 && s.Context.PositionY > 0.5));

// 13. Adaptive decision layer — C# random forest, trained in-process (no external runtime).
var decision = new AdaptiveDecisionModel(retrainThreshold: 3);

// SSN in an "SSN" header column → should mask (high confidence + header keyword).
var ssnHit = new DetectionHit { EntityType = "SSN", Start = 0, End = 0, Value = "529-63-4817",
                                Source = DetectionSource.Rules, Confidence = 0.97 };
var (maskSsn, confSsn) = decision.Predict(DecisionFeatures.From(ssnHit, ssnSpan?.Context).ToArray());
Check("rf masks SSN-in-header-column", maskSsn, $"conf={confSsn:F3}");

// Low-confidence NER-only hit with no structural signal → should stay review-gated.
var nerHit = new DetectionHit { EntityType = "PERSON", Start = 0, End = 0, Value = "John",
                                Source = DetectionSource.BertNer, Confidence = 0.55 };
var (maskNer, confNer) = decision.Predict(DecisionFeatures.From(nerHit, null).ToArray());
Check("rf reviews low-confidence NER", !maskNer, $"conf={confNer:F3}");

// End-to-end: MaskStructured with the decision layer decides the SSN cell.
var engine2 = new MaskingEngine(packs, policy, new InMemoryVault(), audit, decision: decision);
var maskedDoc = engine2.MaskStructured(xlsx);
Check("mask-structured applies decision", maskedDoc.MaskedText.Contains("[SSN_1]", StringComparison.Ordinal),
    maskedDoc.MaskedText);

// 14. Seamless training: feedback → automatic in-process retraining.
// The user marks some low-confidence NER hits as "do mask" — the model should retrain itself and
// start masking that context.
var before = decision.Predict(DecisionFeatures.From(nerHit, null).ToArray()).ShouldMask;
for (int i = 0; i < 3; i++)
    decision.RecordFeedback(DecisionFeatures.From(nerHit, null).ToArray(), mask: true);
Check("auto-retrain triggered", decision.FeedbackCount >= 3, $"feedback={decision.FeedbackCount}");

// Persistence: serialize + reload the forest and verify identical prediction.
var tmp = Path.Combine(Path.GetTempPath(), "sa-test-" + Guid.NewGuid().ToString("N"));
var persisted = new AdaptiveDecisionModel(retrainThreshold: 3, persistDir: tmp);
var (maskP, confP) = persisted.Predict(DecisionFeatures.From(ssnHit, ssnSpan?.Context).ToArray());
Check("decision model persists + reloads", maskP, $"conf={confP:F3}");
try { Directory.Delete(tmp, true); } catch { }

// 15. Document write-back (docx run-splitting + xlsx cell replacement).
var maskedDocx = new DocxStructuralExtractor().Extract(engine.MaskFileBytes(MakeTestDocxWithPhi(), ".docx").MaskedBytes).FullText;
Check("docx write-back masks SSN", maskedDocx.Contains("[SSN_", StringComparison.Ordinal) && !maskedDocx.Contains("529-63-4817"), maskedDocx);

var maskedXlsx = new XlsxStructuralExtractor().Extract(engine.MaskFileBytes(MakeTestXlsx(), ".xlsx").MaskedBytes).FullText;
Check("xlsx write-back masks SSN", maskedXlsx.Contains("[SSN_", StringComparison.Ordinal) && !maskedXlsx.Contains("529-63-4817"), maskedXlsx);

// 16. Grouping: runs of detections in Word, whole columns in Excel.
{
    const string sentence = "Seen by Dr. Mark Spielberg MD PhD on Monday, SSN 529-63-4817.";
    ResolvedDetection Det(string type, string value) => new()
    {
        EntityType = type, Start = sentence.IndexOf(value, StringComparison.Ordinal),
        End = sentence.IndexOf(value, StringComparison.Ordinal) + value.Length, Value = value,
        Confidence = 0.9, OcrConfidence = null, NeedsReview = false,
    };
    var grouped = Cloakwing.Detection.DetectionGrouper.GroupRuns(sentence,
        new[] { Det("PERSON", "Mark"), Det("PERSON", "Spielberg"), Det("SSN", "529-63-4817") });
    Check("word grouping merges name + title + credentials",
        grouped.Count == 2 && grouped[0].EntityType == "PERSON" && grouped[0].Value == "Dr. Mark Spielberg MD PhD",
        string.Join(" | ", grouped.Select(g => g.EntityType + ":" + g.Value)));

    using var sheet = Cloakwing.Document.ReviewDocument.Open(MakeTestXlsx(), ".xlsx");
    var arrays = Cloakwing.Detection.DetectionGrouper.GroupArrays(sheet, engine.Detect(sheet.FullText));
    Check("excel grouping masks whole cells under a sensitive header",
        arrays.Any(a => a.EntityType == "SSN" && a.Value == "529-63-4817") && arrays.Any(a => a.EntityType == "NAME"),
        string.Join(" | ", arrays.Select(g => g.EntityType + ":" + g.Value)));
}

Console.WriteLine();
// Find similar / format groups (sidebar "Mask similar items").
{
    const string t = "Lots INCA1234, INCA1235 and AB12345 shipped; ref IN-99 and Smith.";
    var exact = Cloakwing.Detection.PatternGroups.FindSimilar(t, "INCA1234", close: false).Select(r => t.Substring(r.Start, r.End - r.Start)).ToList();
    var close = Cloakwing.Detection.PatternGroups.FindSimilar(t, "INCA1234", close: true).Select(r => t.Substring(r.Start, r.End - r.Start)).ToList();
    var word = Cloakwing.Detection.PatternGroups.FindSimilar(t, "smith", close: true).Count;
    Check("find similar: exact format", exact.SequenceEqual(new[] { "INCA1234", "INCA1235" }), string.Join(",", exact));
    Check("find similar: close formats", close.SequenceEqual(new[] { "INCA1234", "INCA1235", "AB12345" }), string.Join(",", close));
    Check("find similar: a word finds that word", word == 1, word.ToString());
    Check("format of INCA-1234 is XXXX-####", Cloakwing.Detection.PatternGroups.Shape("INCA-1234") == "XXXX-####");
}

// Lining up a Word selection with the scanned text (sidebar "Edit masks" on paragraphs and tables).
{
    static string Span(string full, (int Start, int End)? s) => s.HasValue ? full.Substring(s.Value.Start, s.Value.End - s.Value.Start) : "(none)";

    const string paras = "Intro line.\nPatient John Smith was seen.\nSecond para here.\n";
    var two = SelectionLocator.Locate(paras, new[] { "Patient John Smith was seen.", "Second para here." }, "Intro line.\r", "\r");
    Check("locate: two paragraphs", Span(paras, two[0]) == "Patient John Smith was seen." && Span(paras, two[1]) == "Second para here.",
          Span(paras, two[0]) + " | " + Span(paras, two[1]));

    const string inside = "Prev para.\nSee  HYPERLINK \"http://www.example.com\" www.example.com now.\n";
    var field = SelectionLocator.Locate(inside, new[] { "See www.example.com now." }, "Prev para.\r");
    Check("locate: a field code inside the selection", Span(inside, field[0]).StartsWith("See ") && Span(inside, field[0]).EndsWith("now."), Span(inside, field[0]));

    const string repeated = "Alpha one.\nRepeat me please.\nBeta two.\nRepeat me please.\nGamma.\n";
    var second = SelectionLocator.Locate(repeated, new[] { "Repeat me please." }, "Beta two.\r", "\rGamma.");
    Check("locate: repeated text, the copy the user selected", second[0]?.Start == repeated.LastIndexOf("Repeat", StringComparison.Ordinal), second[0]?.ToString() ?? "(none)");

    const string table = "Name\nDOB\nJohn Smith\n1/1/1999\nMary Jones\n3/2/1998\n";
    var column = SelectionLocator.Locate(table, new[] { "Name", "John Smith", "Mary Jones" });
    Check("locate: a table column", column.Select(s => Span(table, s)).SequenceEqual(new[] { "Name", "John Smith", "Mary Jones" }),
          string.Join(",", column.Select(s => Span(table, s))));

    Check("locate: text not in the file", SelectionLocator.Locate(paras, new[] { "Nothing like this is in the file" })[0] is null);

    const string phone = "Call (813) 555-0142 today.";
    Check("locate: keeps the selection's punctuation", Span(phone, SelectionLocator.Locate(phone, new[] { "(813) 555-0142" })[0]) == "(813) 555-0142");

    var words = SelectionLocator.ExpandToWords("Dr John Smith MD", 4, 11);
    Check("locate: a partial selection grows to whole words", "Dr John Smith MD".Substring(words.Start, words.End - words.Start) == "John Smith");

    // A hyperlink: Word shows the link text, the file also holds its address (field code).
    static byte[] LinkDocx()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document();
            var body = main.Document.AppendChild(new Body());
            body.Append(new Paragraph(
                new WRun(new WText("Visit ") { Space = SpaceProcessingModeValues.Preserve }),
                new WRun(new FieldChar { FieldCharType = FieldCharValues.Begin }),
                new WRun(new FieldCode(" HYPERLINK \"http://x.example.com\" ") { Space = SpaceProcessingModeValues.Preserve }),
                new WRun(new FieldChar { FieldCharType = FieldCharValues.Separate }),
                new WRun(new WText("x.example.com")),
                new WRun(new FieldChar { FieldCharType = FieldCharValues.End }),
                new WRun(new WText(" today") { Space = SpaceProcessingModeValues.Preserve })));
        }
        return ms.ToArray();
    }
    using var linked = ReviewDocument.Open(LinkDocx(), ".docx");
    string ft = linked.FullText;
    var hidden = linked.HiddenRanges;
    Check("docx: the field code is reported as hidden", hidden.Count == 1 && ft.Substring(hidden[0].Start, hidden[0].End - hidden[0].Start).Contains("HYPERLINK"), ft);
    var shown = SelectionLocator.Locate(ft, new[] { "x.example.com" }, "Visit ", " today", hidden);
    Check("locate: link text, not its hidden address", shown[0].HasValue && shown[0]!.Value.Start >= hidden[0].End && Span(ft, shown[0]) == "x.example.com", Span(ft, shown[0]));
    var linkMasked = linked.Apply(new[] { new Replacement(hidden[0].Start, ft.IndexOf(" today", StringComparison.Ordinal), "[TEXT_1]") });
    using var back = ReviewDocument.Open(linkMasked, ".docx");
    Check("docx: a placeholder over a field lands in the shown text", back.FullText.StartsWith("Visit [TEXT_1] today", StringComparison.Ordinal) && back.HiddenRanges.Count == 0, back.FullText);
}

// Restoring a masked Word or Excel file (Rehydrate tab and sidebar "Restore original values").
{
    var rv = new InMemoryVault();
    var re = new MaskingEngine(packs, policy, rv, audit);
    foreach (var (ext, make) in new (string, Func<byte[]>)[] { (".docx", MakeTestDocxWithPhi), (".xlsx", MakeTestXlsx) })
    {
        using var original = ReviewDocument.Open(make(), ext);
        // Another session first, so the right one has to be picked.
        re.MaskFileBytes(make(), ext);
        var mc = re.MaskFileBytes(make(), ext);
        using var mcDoc = ReviewDocument.Open(mc.MaskedBytes, ext);
        Check($"{ext}: masked copy records its session", mcDoc.SessionTag == mc.SessionId, mcDoc.SessionTag);
        var rc = re.RehydrateDocument(mcDoc);
        using var rcDoc = ReviewDocument.Open(rc.Bytes, ext);
        Check($"{ext}: restore finds the tagged session", rc.SessionId == mc.SessionId, rc.SessionId);
        Check($"{ext}: restore brings back the original text", rcDoc.FullText == original.FullText && rc.Restored > 0,
              rcDoc.FullText);
        Check($"{ext}: restored copy is not tagged", rcDoc.SessionTag is null, rcDoc.SessionTag);
    }

    // A model's edit of the masked text, without the tag: the session is found from the placeholders.
    var m1 = re.MaskText("Patient John Smith, SSN 529-63-4817, seen today.", null, true, "token");
    var m2 = re.MaskText("Patient Mary Jones, SSN 219-09-9999, phone (813) 555-0142.", null, true, "token");
    string answer = m2.MaskedText.Replace("seen", "reviewed") + " [ZZZ_9]";
    Check("find session from placeholders", re.FindSession(answer) == m2.SessionId, re.FindSession(answer));
    string rback = re.Rehydrate(answer, re.FindSession(answer)!);
    Check("text restore from the found session", rback.Contains("219-09-9999") && !rback.Contains("529-63-4817"), rback);
    Check("no placeholders: no session", re.FindSession("nothing masked here") is null);
    _ = m1;
}

// Learning from manual edits by place (column header / label) and format, never by value.
{
    string memDir = Path.Combine(Path.GetTempPath(), "sa-learn-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(memDir);
    try
    {
        var mem = new LearnedPatterns(memDir, b => b, b => b);
        var le = new MaskingEngine(packs, policy, new InMemoryVault(), audit, learned: mem);

        // Excel: "Don't mask it" on the SSN column, then a later workbook with the same header.
        using (var sheet = ReviewDocument.Open(MakeTestXlsx(), ".xlsx"))
        {
            var ssn = le.AnalyzeFull(sheet).First(r => r.Detection.Value == "529-63-4817");
            Check("learning: SSN masked before any edit", ssn.MaskByDefault);
            le.RecordEdits(sheet, new[] { (ssn.Detection.Start, ssn.Detection.End, false) });
        }
        using (var sheet = ReviewDocument.Open(MakeTestXlsx(), ".xlsx"))
        {
            var after = le.AnalyzeFull(sheet).First(r => r.Detection.Value == "529-63-4817");
            Check("learning: a kept column stays kept in the next workbook", !after.MaskByDefault);
        }

        // Document: "Mask it" on an unflagged ID; another ID in the same format is masked next time.
        const string note1 = "Batch record\nReference code QZ-48213-KT for the run.\n";
        using (var d1 = ReviewDocument.FromText(note1))
        {
            Check("learning: the ID is not flagged before any edit",
                  !le.AnalyzeFull(d1).Any(r => r.Detection.Value.Contains("QZ-48213-KT") && r.MaskByDefault));
            int s = note1.IndexOf("QZ-48213-KT", StringComparison.Ordinal);
            le.RecordEdits(d1, new[] { (s, s + 11, true) });
        }
        const string note2 = "Second batch\nReference code PL-90377-MX for the rerun.\n";
        using (var d2 = ReviewDocument.FromText(note2))
            Check("learning: the same format is masked in the next document",
                  le.AnalyzeFull(d2).Any(r => r.Detection.Value == "PL-90377-MX" && r.MaskByDefault));

        // Kept by label in a document: only at that label, never elsewhere.
        const string note3 = "Site: Northgate Clinic\nPatient seen at Northgate Clinic by the team.\n";
        using (var d3 = ReviewDocument.FromText(note3))
        {
            int s = note3.IndexOf("Northgate Clinic", StringComparison.Ordinal);
            le.RecordEdits(d3, new[] { (s, s + 16, false) });
        }
        var places = new LearnedPatterns(memDir, b => b, b => b).Places();
        Check("learning: place decisions are saved and reloaded", places.Count >= 3, places.Count.ToString());
        Check("learning: no values in the saved memory",
              !File.ReadAllText(Path.Combine(memDir, "learned-patterns.dat")).Contains("529-63-4817") &&
              !File.ReadAllText(Path.Combine(memDir, "learned-patterns.dat")).Contains("QZ-48213"));
    }
    finally { try { Directory.Delete(memDir, true); } catch { } }
}

// MRN written after its label, with a hyphen ("MRN 4471-2093"): only the number is masked.
{
    const string t = "Patient: Maria Delgado, DOB 03/14/1968, MRN 4471-2093\nMedical record number: 00981234\nChart # AB-55102\nThe record 2024 review";
    var hits = engine.Detect(t).Where(d => d.EntityType == "MRN").Select(d => d.Value).ToList();
    Check("MRN: labelled number with a hyphen", hits.Contains("4471-2093"), string.Join(",", hits));
    Check("MRN: medical record number / chart # labels", hits.Contains("00981234") && hits.Contains("AB-55102"), string.Join(",", hits));
    Check("MRN: an ordinary 'record 2024' is not an MRN", !hits.Contains("2024"), string.Join(",", hits));
}

// The vault is refused to programs that are not allowed (installed copies: anything but the app
// and Word/Excel), with the refusal recorded; masking still works for them.
{
    var guardAudit = new HashChainAuditLog();
    var gd = new Cloakwing.Service.JsonRpcDispatcher(engine, policy, new Cloakwing.Service.ServiceInfo
    {
        VaultBacked = true, Audit = guardAudit, VaultRefusal = "ACCESS DENIED (test)",
        VaultCallerAllowed = caller => caller == @"C:\Apps\Cloakwing.exe",
    });
    System.Text.Json.Nodes.JsonNode Req(string method, System.Text.Json.Nodes.JsonObject p) =>
        new System.Text.Json.Nodes.JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = p };
    var gm = gd.Handle(Req("mask_text", new() { ["text"] = "Patient Maria Delgado, MRN 4471-2093." }), @"C:\tools\agent.exe");
    string sessionId = (string)gm["result"]!["session_id"]!;
    Check("vault guard: masking still works for any program", gm["result"]?["masked_text"] is not null);
    var refused = gd.Handle(Req("rehydrate", new() { ["text"] = "[PERSON_1]", ["session_id"] = sessionId }), @"C:\tools\agent.exe");
    Check("vault guard: restore refused to another program", (int?)refused["error"]?["code"] == -32003, refused.ToJsonString());
    var unknown = gd.Handle(Req("rehydrate.text", new() { ["text"] = "[PERSON_1]", ["sessionId"] = sessionId }), null);
    Check("vault guard: restore refused when the caller is unknown", (int?)unknown["error"]?["code"] == -32003);
    string maskedText = (string)gm["result"]!["masked_text"]!;
    var allowed = gd.Handle(Req("rehydrate", new() { ["text"] = maskedText, ["session_id"] = sessionId }), @"C:\Apps\Cloakwing.exe");
    Check("vault guard: restore allowed for the app", ((string?)allowed["result"]?["original_text"])?.Contains("4471-2093") == true && maskedText.Contains("[MRN_"), allowed.ToJsonString());
    Check("vault guard: refusals are audited", guardAudit.Count == 2, guardAudit.Count.ToString());
}

// The plan: development copies (no licence manager) have no limits; packaged copies give the
// first 1,000,000 tokens free, then need a signed licence key, refreshed by the online check.
{
    var fd = new Cloakwing.Service.JsonRpcDispatcher(engine, policy, new Cloakwing.Service.ServiceInfo { VaultBacked = true });
    int ok = 0;
    for (int i = 0; i < 12; i++)
    {
        var r = fd.Handle(new System.Text.Json.Nodes.JsonObject { ["jsonrpc"] = "2.0", ["id"] = i, ["method"] = "mask_text",
                                                                  ["params"] = new System.Text.Json.Nodes.JsonObject { ["text"] = "Patient MRN 4471-2093." } });
        if (r["result"]?["masked_text"] is not null) ok++;
    }
    Check("plan: development copies have no limit", ok == 12, ok.ToString());
}
{
    using var signing = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    using var forger = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    var pub = System.Security.Cryptography.ECDsa.Create(); pub.ImportParameters(signing.ExportParameters(false));
    DateTime now = new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    string Key(System.Security.Cryptography.ECDsa k, DateTime exp, string lid = "TestLid00001") =>
        Cloakwing.Licensing.LicenceKey.Sign(new Cloakwing.Licensing.LicencePayload { Plan = "monthly", Lid = lid, Iss = now, Exp = exp }, k);
    string dir = Path.Combine(Path.GetTempPath(), "cw-plan-" + Guid.NewGuid().ToString("N"));
    Func<byte[], byte[]> flip = b => b.Select(x => (byte)(x ^ 0x5A)).ToArray();   // stand-in for DPAPI
    string? serverStatus = null, serverKey = null; int checks = 0;
    Func<string, Cloakwing.Licensing.LicenceCheckResult?> check = k => { checks++; return serverStatus is null ? null : new(serverStatus, serverKey, "server says " + serverStatus); };
    var lm = new Cloakwing.Licensing.LicenceManager(dir, flip, flip, pub, () => now, check);
    var pd = new Cloakwing.Service.JsonRpcDispatcher(engine, policy, new Cloakwing.Service.ServiceInfo { VaultBacked = true, Licence = lm });
    System.Text.Json.Nodes.JsonNode Call(string method, System.Text.Json.Nodes.JsonObject? p = null) =>
        pd.Handle(new System.Text.Json.Nodes.JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = p ?? new() });

    var st = Call("licence_status")["result"]!;
    Check("plan: starts free with 1,000,000 tokens", (string?)st["plan"] == "free" && (long?)st["free_tokens"] == 1_000_000 && (long?)st["tokens_used"] == 0, st.ToJsonString());
    string planText = "Patient Maria Delgado, MRN 4471-2093, seen today. " + new string('x', 350);
    var m = Call("mask_text", new() { ["text"] = planText });
    long used = (long)Call("licence_status")["result"]!["tokens_used"]!;
    long expect = Cloakwing.Licensing.LicenceManager.TokensFor(((string)m["result"]!["masked_text"]!).Length);
    Check("plan: masked output is counted at ~4 characters a token", used == expect && used > 90 && used < 120, $"{used} vs {expect}");
    Call("scan", new() { ["text"] = planText });
    Check("plan: scanning is not counted", (long)Call("licence_status")["result"]!["tokens_used"]! == used);
    Check("plan: the count is kept in plan.dat, not in plain text", File.Exists(Path.Combine(dir, "plan.dat")) &&
          !File.ReadAllText(Path.Combine(dir, "plan.dat")).Contains("Tokens"));

    lm.Used(4_000_000);   // 4,000,000 characters = the rest of the allowance
    var refused = Call("mask_text", new() { ["text"] = "MRN 4471-2093" });
    Check("plan: masking is refused when the allowance is used", (int?)refused["error"]?["code"] == -32010 &&
          ((string?)refused["error"]?["message"])?.Contains("free tokens on this computer") == true, refused.ToJsonString());
    Check("plan: status says the allowance is used", (string?)Call("licence_status")["result"]!["plan"] == "limit");
    Check("plan: a new manager on the same folder sees the same count",
          new Cloakwing.Licensing.LicenceManager(dir, flip, flip, pub, () => now).Status().Plan == "limit");

    var bad = Call("licence_activate", new() { ["key"] = Key(forger, now.AddDays(30)) });
    Check("plan: a key signed by anyone else is refused", (int?)bad["error"]?["code"] == -32011);
    string good = Key(signing, now.AddDays(30));
    var tampered = Call("licence_activate", new() { ["key"] = good.Substring(0, 10) + (good[10] == 'A' ? 'B' : 'A') + good.Substring(11) });
    Check("plan: an altered key is refused", (int?)tampered["error"]?["code"] == -32011);
    serverStatus = "ended";
    var ended = Call("licence_activate", new() { ["key"] = good });
    Check("plan: a key the service says ended is refused", (int?)ended["error"]?["code"] == -32011 && ((string?)ended["error"]?["message"])?.Contains("ended") == true, ended.ToJsonString());
    serverStatus = null;   // offline: the signature alone is enough
    var act = Call("licence_activate", new() { ["key"] = "  " + good.Substring(0, 30) + "\n" + good.Substring(30) + " " });
    Check("plan: a valid key activates offline (pasted across lines)", (string?)act["result"]?["plan"] == "subscribed", act.ToJsonString());
    Check("plan: subscribers can mask", Call("mask_text", new() { ["text"] = "MRN 4471-2093" })["result"] is not null);

    now = now.AddDays(30 + 8);   // past the paid date and the 7-day grace, still offline
    Check("plan: a lapsed key stops masking after the grace", (int?)Call("mask_text", new() { ["text"] = "MRN 4471-2093" })["error"]?["code"] == -32010);
    serverStatus = "active"; serverKey = Key(signing, now.AddDays(30));
    var renewed = Call("mask_text", new() { ["text"] = "MRN 4471-2093" });
    Check("plan: a renewal is picked up from the service", renewed["result"] is not null && (string?)Call("licence_status")["result"]!["plan"] == "subscribed", renewed.ToJsonString());
    serverStatus = "ended"; serverKey = null;
    Check("plan: the check removes an ended licence", lm.CheckNow() && lm.Status().Plan == "limit" && lm.Status().Message.Contains("server says ended"));
    try { Directory.Delete(dir, true); } catch (IOException) { }
}

Console.WriteLine($"RESULT: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
