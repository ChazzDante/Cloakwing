namespace Cloakwing.Document;

/// <summary>Dispatches structural extraction by file extension.</summary>
public static class StructuralDocumentParser
{
    public static StructuredDocument Parse(byte[] bytes, string extension)
    {
        IStructuralExtractor extractor = extension.ToLowerInvariant() switch
        {
            ".xlsx" => new XlsxStructuralExtractor(),
            ".docx" => new DocxStructuralExtractor(),
            _ => throw new NotSupportedException($"Unsupported structural format: {extension}")
        };
        return extractor.Extract(bytes);
    }

    public static bool Supports(string extension) =>
        extension.ToLowerInvariant() is ".xlsx" or ".docx";
}
