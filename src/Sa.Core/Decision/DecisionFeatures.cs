using Cloakwing.Detection;
using Cloakwing.Document;

namespace Cloakwing.Decision;

/// <summary>
/// The canonical feature vector for the decision-layer random forest. The order and ordinals here
/// MUST match <c>scripts/train_rf.py</c> — this is the contract between training and inference.
///
/// 14 features (index : meaning):
///   0  source          rules=0 dictionary=1 context=2 ner=3 ocr=4
///   1  confidence      detection confidence (0..1)
///   2  ner_confidence  NER confidence if the hit came from NER, else 0
///   3  ocr_confidence  OCR confidence if the text came from OCR, else 0
///   4  format          txt=0 xlsx=1 docx=2 pdf=3 image=4
///   5  is_table_cell   0/1
///   6  is_heading      0/1
///   7  is_header       0/1 (xlsx header row)
///   8  cell_type       string=0 number=1 date=2 boolean=3 other=4
///   9  page_number     int
///  10  position_x      0..1 (left)
///  11  position_y      0..1 (top)
///  12  header_keyword  0/1 (column/row header contains a sensitive keyword)
///  13  entity_category person=0 org=1 location=2 identifier=3 contact=4 date=5 other=6
/// </summary>
public sealed class DecisionFeatures
{
    public const int FeatureCount = 14;

    public static int SourceOrdinal(DetectionSource s) => s switch
    {
        DetectionSource.Rules => 0,
        DetectionSource.Dictionary => 1,
        DetectionSource.Context => 2,
        DetectionSource.BertNer => 3,
        DetectionSource.Ocr => 4,
        _ => 0,
    };

    public static int FormatOrdinal(string? f) => f switch
    {
        "txt" => 0, "xlsx" => 1, "docx" => 2, "pdf" => 3, "image" => 4, _ => 0,
    };

    public static int CellTypeOrdinal(string? t) => t switch
    {
        "string" => 0, "number" => 1, "date" => 2, "boolean" => 3, _ => 4,
    };

    public static int EntityCategoryOrdinal(string type) => type switch
    {
        "PERSON" => 0,
        "ORG" => 1,
        "LOC" or "ADDRESS" or "LOCATION" => 2,
        "SSN" or "MRN" or "NPI" or "DEA" or "CREDIT_CARD" or "ZIP"
            or "ACCESSION" or "LOT_NUMBER" or "SAMPLE_ID" or "PROTOCOL" or "STUDY_ID"
            or "INSTRUMENT" or "DEVIATION_CAPA" or "SOP" => 3,
        "PHONE" or "EMAIL" => 4,
        "DATE" => 5,
        _ => 6,
    };

    private static readonly string[] SensitiveHeaderKeywords =
    {
        "name", "patient", "subject", "ssn", "social", "mrn", "medical record", "dob", "date of birth",
        "birth", "phone", "email", "address", "zip", "postal", "id", "identifier", "number", "age",
        "gender", "sex", "diagnosis", "result", "lot", "batch", "sample", "sponsor", "site",
    };

    public required double Source { get; init; }
    public required double Confidence { get; init; }
    public required double NerConfidence { get; init; }
    public required double OcrConfidence { get; init; }
    public required double Format { get; init; }
    public required double IsTableCell { get; init; }
    public required double IsHeading { get; init; }
    public required double IsHeader { get; init; }
    public required double CellType { get; init; }
    public required double PageNumber { get; init; }
    public required double PositionX { get; init; }
    public required double PositionY { get; init; }
    public required double HeaderKeyword { get; init; }
    public required double EntityCategory { get; init; }

    public float[] ToArray() => new[]
    {
        (float)Source, (float)Confidence, (float)NerConfidence, (float)OcrConfidence,
        (float)Format, (float)IsTableCell, (float)IsHeading, (float)IsHeader,
        (float)CellType, (float)PageNumber, (float)PositionX, (float)PositionY,
        (float)HeaderKeyword, (float)EntityCategory,
    };

    /// <summary>Build the feature vector for a detection + its structural context.</summary>
    public static DecisionFeatures From(DetectionHit detection, StructuralContext? ctx)
    {
        bool headerKeyword = HasSensitiveKeyword(ctx?.ColumnHeader) || HasSensitiveKeyword(ctx?.RowHeader);
        return new DecisionFeatures
        {
            Source = SourceOrdinal(detection.Source),
            Confidence = detection.Confidence,
            NerConfidence = detection.Source == DetectionSource.BertNer ? detection.Confidence : 0,
            OcrConfidence = detection.OcrConfidence ?? 0,
            Format = FormatOrdinal(ctx?.Format),
            IsTableCell = ctx?.IsTableCell == true ? 1 : 0,
            IsHeading = ctx?.HeadingLevel is not null ? 1 : 0,
            IsHeader = ctx?.IsHeaderRow == true ? 1 : 0,
            CellType = CellTypeOrdinal(ctx?.CellType),
            PageNumber = ctx?.PageNumber ?? 0,
            PositionX = ctx?.PositionX ?? 0,
            PositionY = ctx?.PositionY ?? 0,
            HeaderKeyword = headerKeyword ? 1 : 0,
            EntityCategory = EntityCategoryOrdinal(detection.EntityType),
        };
    }

    public static bool HasSensitiveKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return SensitiveHeaderKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
    }
}
