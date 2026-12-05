namespace Cloakwing.Ocr;

/// <summary>Contract for the OCR layer. Implementations must be fully offline.</summary>
public interface IOcrEngine
{
    /// <summary>OCR a single image (already preprocessed by the caller or the engine).</summary>
    OcrPage Recognize(byte[] imageBytes, string language = "eng");

    /// <summary>Detect signature/handwriting/stamp/barcode regions and return their boxes.</summary>
    IReadOnlyList<Region> DetectRegions(byte[] imageBytes);
}

/// <summary>A non-text region (handwriting, stamp, signature, barcode/QR).</summary>
public sealed record Region(string Kind, BoundingBox Box, string? DecodedPayload);
