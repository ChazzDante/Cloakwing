using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Cloakwing.Document;

/// <summary>
/// Extracts text + structural context from a .docx: heading level per paragraph, and column/row
/// header context for table cells (first row = column header, first column = row header). Exact
/// page position is not available without rendering; heading + table context are used instead.
/// </summary>
public sealed class DocxStructuralExtractor : IStructuralExtractor
{
    public string Format => "docx";

    public StructuredDocument Extract(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        var body = doc.MainDocumentPart?.Document?.Body
            ?? throw new InvalidDataException("Not a valid docx");

        var sb = new StringBuilder();
        var spans = new List<StructuredSpan>();
        ExtractChildren(body, sb, spans, inTable: false, columnHeader: null, rowHeader: null);
        return new StructuredDocument(sb.ToString(), spans);
    }

    private void ExtractChildren(OpenXmlElement parent, StringBuilder sb, List<StructuredSpan> spans,
                                 bool inTable, string? columnHeader, string? rowHeader)
    {
        foreach (var child in parent.ChildElements)
        {
            switch (child)
            {
                case Paragraph p:
                    ExtractParagraph(p, sb, spans, inTable, columnHeader, rowHeader);
                    break;
                case Table t:
                    ExtractTable(t, sb, spans);
                    break;
            }
        }
    }

    private void ExtractParagraph(Paragraph p, StringBuilder sb, List<StructuredSpan> spans,
                                  bool inTable, string? columnHeader, string? rowHeader)
    {
        string text = p.InnerText;
        if (text.Length == 0) return;

        string style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
        bool isHeading = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase);

        int start = sb.Length;
        sb.Append(text).Append('\n');

        spans.Add(new StructuredSpan(start, start + text.Length, text, new StructuralContext
        {
            Format = "docx",
            HeadingLevel = isHeading ? style : null,
            IsTableCell = inTable,
            ColumnHeader = columnHeader,
            RowHeader = rowHeader,
        }));
    }

    private void ExtractTable(Table table, StringBuilder sb, List<StructuredSpan> spans)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (rows.Count == 0) return;

        // First row = column headers; first cell of each row = row header.
        var columnHeaders = new Dictionary<int, string>();
        for (int c = 0; c < rows[0].Elements<TableCell>().Count(); c++)
            columnHeaders[c] = rows[0].Elements<TableCell>().ElementAt(c).InnerText.Trim();

        for (int r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Elements<TableCell>().ToList();
            string rowHeader = cells.Count > 0 ? cells[0].InnerText.Trim() : "";
            for (int c = 0; c < cells.Count; c++)
            {
                string colHeader = r == 0 ? "" : (columnHeaders.TryGetValue(c, out var ch) ? ch : "");
                ExtractChildren(cells[c], sb, spans, inTable: true, columnHeader: colHeader,
                                rowHeader: c == 0 ? "" : rowHeader);
            }
        }
    }
}
