namespace Cloakwing.Document;

/// <summary>
/// Structural (provenance) context of a text span: where it lives in the document. These features
/// are consumed by the decision layer (random forest) so it can learn user preferences such as
/// "always mask the 'Patient Name' column" or "ignore headings on page 1".
/// </summary>
public sealed record StructuralContext
{
    public string Format { get; init; } = "txt";   // txt | xlsx | docx | pdf | image
    public string? SheetName { get; init; }        // xlsx
    public string? ColumnHeader { get; init; }     // xlsx: header text of the cell's column
    public string? RowHeader { get; init; }        // xlsx: header text of the cell's row
    public string? CellType { get; init; }         // xlsx: string | number | date | boolean | formula
    public bool IsTableCell { get; init; }         // xlsx/docx/pdf: content inside a table
    public bool IsHeaderRow { get; init; }         // xlsx: the span is itself a header cell
    public string? HeadingLevel { get; init; }     // docx: "Heading1", "Heading2", ...
    public int PageNumber { get; init; }           // pdf: 1-based
    public double PositionX { get; init; }         // pdf/docx: normalized 0..1 (left)
    public double PositionY { get; init; }         // pdf/docx: normalized 0..1 (top)
}

/// <summary>A text span with its structural context. Start/End are offsets into the full text.</summary>
public sealed record StructuredSpan(int Start, int End, string Text, StructuralContext Context);

/// <summary>Extracted structured text: the concatenated text plus per-span structural context.</summary>
public sealed record StructuredDocument(string FullText, IReadOnlyList<StructuredSpan> Spans);

/// <summary>Contract for a structural extractor for one file format.</summary>
public interface IStructuralExtractor
{
    string Format { get; }
    StructuredDocument Extract(byte[] bytes);
}
