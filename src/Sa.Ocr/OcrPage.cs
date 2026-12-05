namespace Cloakwing.Ocr;

/// <summary>Pixel bounding box in original (untransformed) image coordinates.</summary>
public readonly record struct BoundingBox(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;

    public BoundingBox Pad(int px) =>
        new(Math.Max(0, Left - px), Math.Max(0, Top - px), Right + px, Bottom + px);

    public BoundingBox Union(BoundingBox other) =>
        new(Math.Min(Left, other.Left), Math.Min(Top, other.Top),
            Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
}

/// <summary>One recognized character with its confidence and pixel box.</summary>
public sealed record OcrChar(char Character, double Confidence, BoundingBox Box);

/// <summary>A recognized word (used for confidence flags and word-level review).</summary>
public sealed record OcrWord(string Text, double Confidence, BoundingBox Box);

/// <summary>
/// A fully OCR'd page. <see cref="Text"/> is the canonical string the rules engine and BERT-Lite
/// consume; <see cref="Chars"/> preserves the offset→pixel mapping so detections can be redacted.
/// </summary>
public sealed class OcrPage
{
    public required string Text { get; init; }
    public required IReadOnlyList<OcrChar> Chars { get; init; }
    public required IReadOnlyList<OcrWord> Words { get; init; }

    public double AverageConfidence => Words.Count == 0 ? 0 : Words.Average(w => w.Confidence);
    public bool LowConfidence { get; init; }          // whole-page flag (cannot auto-approve)
    public bool HasSignatureRegion { get; init; }
    public bool HasStampRegion { get; init; }
    public bool HasBarcodeRegion { get; init; }

    /// <summary>Union of the character boxes for [start, end), padded.</summary>
    public BoundingBox BoxesFor(int start, int end, int paddingPx = 2)
    {
        BoundingBox? acc = null;
        for (int i = start; i < end && i < Chars.Count; i++)
        {
            acc = acc is null ? Chars[i].Box : acc.Value.Union(Chars[i].Box);
        }
        return (acc ?? new BoundingBox(0, 0, 0, 0)).Pad(paddingPx);
    }
}
