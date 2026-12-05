namespace Cloakwing.Detection;

/// <summary>Contract for every detection layer. Implementations must be deterministic.</summary>
public interface IDetector
{
    string Name { get; }
    IEnumerable<DetectionHit> Detect(string text, DetectionContext context);
}

/// <summary>Context passed to detectors: whether text is OCR-sourced and the active policy.</summary>
public sealed record DetectionContext(bool IsOcrText, string? PolicyName = null);
