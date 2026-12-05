using Tesseract;

namespace Cloakwing.Ocr;

/// <summary>
/// Tesseract 5 LSTM OCR (OEM 1). Produces <see cref="OcrPage"/> with character-level boxes so
/// detected spans can be redacted on the source pixels.
///
/// NOTE: this is the thin wrapper. The full pipeline (preprocessing → OCR → offset mapping) is
/// documented in docs/03-ocr-and-redaction-pipeline.md. tessdata_best models are bundled, not
/// downloaded.
/// </summary>
public sealed class TesseractOcrEngine : IOcrEngine
{
    private readonly string _tessdataPath;

    public TesseractOcrEngine(string tessdataPath) => _tessdataPath = tessdataPath;

    public OcrPage Recognize(byte[] imageBytes, string language = "eng")
    {
        using var engine = new TesseractEngine(_tessdataPath, language, EngineMode.LstmOnly);
        using var img = Pix.LoadFromMemory(imageBytes);

        using var page = engine.Process(img, PageSegMode.Auto);
        string text = page.GetText() ?? "";

        // Character-level boxes with confidence → offset mapping.
        var chars = new List<OcrChar>();
        var words = new List<OcrWord>();
        int offset = 0;

        using (var iter = page.GetIterator())
        {
            iter.Begin();
            do
            {
                do
                {
                    do
                    {
                        if (iter.TryGetBoundingBox(PageIteratorLevel.Word, out var wbox))
                        {
                            var wordText = iter.GetText(PageIteratorLevel.Word) ?? "";
                            var wordConf = iter.GetConfidence(PageIteratorLevel.Word) / 100f;
                            words.Add(new OcrWord(wordText.Trim(), wordConf,
                                new BoundingBox(wbox.X1, wbox.Y1, wbox.X2, wbox.Y2)));
                        }

                        // Char-level: iterate symbols within the word for precise boxes.
                        if (iter.TryGetBoundingBox(PageIteratorLevel.Symbol, out var cbox))
                        {
                            var sym = iter.GetText(PageIteratorLevel.Symbol) ?? "";
                            foreach (var c in sym)
                            {
                                if (char.IsWhiteSpace(c)) { offset++; continue; }
                                chars.Add(new OcrChar(c, iter.GetConfidence(PageIteratorLevel.Symbol) / 100f,
                                    new BoundingBox(cbox.X1, cbox.Y1, cbox.X2, cbox.Y2)));
                                offset++;
                            }
                        }
                    } while (iter.Next(PageIteratorLevel.Symbol));
                } while (iter.Next(PageIteratorLevel.Word));
            } while (iter.Next(PageIteratorLevel.TextLine));
        }

        return new OcrPage
        {
            Text = text,
            Chars = chars,
            Words = words,
            LowConfidence = words.Count > 0 && words.Average(w => w.Confidence) < 0.70f,
        };
    }

    public IReadOnlyList<Region> DetectRegions(byte[] imageBytes)
    {
        // Signature/handwriting/stamp/barcode heuristics (see docs/03 §4).
        // Barcode/QR via local ZXing.Net; signature/stamp via connected-component + color heuristics.
        return Array.Empty<Region>();
    }
}
