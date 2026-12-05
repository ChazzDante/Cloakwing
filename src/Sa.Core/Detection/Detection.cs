namespace Cloakwing.Detection;

/// <summary>Which layer produced a detection. Recorded in the audit log.</summary>
public enum DetectionSource
{
    Rules,      // deterministic regex + checksum (validated core)
    Dictionary, // org-editable term list
    Context,    // keyword-proximity rule
    BertNer,     // ML NER safety net (always flagged for review unless policy allows)
    Ocr         // derived from OCR text (carries OCR confidence)
}

/// <summary>Risk tier of an entity type (drives review + masking defaults).</summary>
public enum EntityRisk
{
    Low,
    Medium,
    High,
    Critical
}

/// <summary>
/// A single detected sensitive span. Start/End are offsets into the canonical text of a document,
/// OCR page, or free-text string.
/// </summary>
public sealed record DetectionHit
{
    public required string EntityType { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required string Value { get; init; }
    public required DetectionSource Source { get; init; }
    public required double Confidence { get; init; }       // 0..1

    /// <summary>OCR confidence (0..1) when the text came from OCR, else null.</summary>
    public double? OcrConfidence { get; init; }

    /// <summary>True when this hit must be human-reviewed before masking.</summary>
    public bool NeedsReview { get; init; }

    /// <summary>Set after review approval (persisted in vault + audit).</summary>
    public bool Approved { get; init; }

    /// <summary>Rule id / dictionary id / model label that produced this hit.</summary>
    public string? RuleId { get; init; }

    public int Length => End - Start;

    /// <summary>Combined ranking score for the review UI (OCR confidence × detection confidence).</summary>
    public double ReviewScore => (OcrConfidence ?? 1.0) * Confidence;
}

/// <summary>Merged, resolved detection ready for masking. Produced by <see cref="Resolver"/>.</summary>
public sealed record ResolvedDetection
{
    public required string EntityType { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required string Value { get; init; }
    public required double Confidence { get; init; }
    public required double? OcrConfidence { get; init; }
    public required bool NeedsReview { get; init; }
    public IReadOnlyList<DetectionHit> Evidence { get; init; } = Array.Empty<DetectionHit>();
}
