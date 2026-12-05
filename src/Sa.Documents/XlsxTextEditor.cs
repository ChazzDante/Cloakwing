using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Cloakwing.Engine;

namespace Cloakwing.Document;

/// <summary>Where one cell's text sits in <see cref="XlsxTextEditor.FullText"/>.</summary>
public sealed record XlsxCellInfo(string Sheet, int Row, int Col, int Start, int End);

/// <summary>
/// Maps the concatenated cell text of an .xlsx back to its cells so masked placeholders can be
/// written back. Cells are atomic, so a replacement simply overwrites the cell value.
/// Shared-string cells are resolved to their text; a masked cell is rewritten as an inline string,
/// and on save every shared string that no cell uses any more is blanked, so a masked value does
/// not stay behind in the file. Cell comments are read and masked too, and the author names on
/// comments and in the document properties are cleared.
/// </summary>
public sealed class XlsxTextEditor : IDisposable
{
    private readonly SpreadsheetDocument _doc;
    private readonly MemoryStream _stream;
    private readonly List<Segment> _segments = new();
    private readonly List<XlsxCellInfo> _cells = new();
    private readonly List<string> _sharedStrings = new();

    /// <summary>A piece of text in the workbook: a cell, or the text of a cell comment.</summary>
    private sealed record Segment(Func<string> Get, Action<string> Set, int DocStart, int DocEnd);

    public XlsxTextEditor(byte[] bytes)
    {
        _stream = new MemoryStream();
        _stream.Write(bytes, 0, bytes.Length);
        _stream.Position = 0;
        _doc = SpreadsheetDocument.Open(_stream, true);
        FullText = BuildText();
        SessionId = SessionTag.Read(_doc.CustomFilePropertiesPart);
    }

    public string FullText { get; }

    /// <summary>The masking session recorded in a masked copy, or null.</summary>
    public string? SessionId { get; }

    /// <summary>Every non-empty cell with its sheet, 1-based row/column, and offsets in FullText.</summary>
    public IReadOnlyList<XlsxCellInfo> Cells => _cells;

    public void ApplyReplacements(IEnumerable<Replacement> replacements)
    {
        foreach (var r in replacements.OrderByDescending(x => x.Start))
            ApplyOne(r.Start, r.End, r.Placeholder);
    }

    /// <summary>Save: a masked copy is scrubbed and tagged with its session; a restored copy is written as it is.</summary>
    public byte[] Save(string? sessionId = null, bool scrub = true)
    {
        if (scrub) Scrub();
        if (sessionId is not null)
            SessionTag.Write(() => _doc.CustomFilePropertiesPart, () => _doc.AddCustomFilePropertiesPart(), sessionId);
        else if (!scrub)
            SessionTag.Remove(_doc.CustomFilePropertiesPart);
        _doc.Save();
        return _stream.ToArray();
    }

    /// <summary>Remove what masking leaves behind outside the cells.</summary>
    private void Scrub()
    {
        var wb = _doc.WorkbookPart!;

        // Shared strings no cell points at any more (the originals of masked cells).
        if (wb.SharedStringTablePart?.SharedStringTable is { } sst)
        {
            var used = new HashSet<int>();
            foreach (var ws in wb.WorksheetParts)
                foreach (var cell in ws.Worksheet!.Descendants<Cell>())
                    if (cell.DataType?.Value == CellValues.SharedString &&
                        int.TryParse(cell.CellValue?.InnerText, out int idx)) used.Add(idx);
            int i = 0;
            foreach (var item in sst.Elements<SharedStringItem>().ToList())
            {
                if (!used.Contains(i))
                {
                    item.RemoveAllChildren();
                    item.AppendChild(new Text(""));
                }
                i++;
            }
        }

        // Comment authors, and who created / last saved the workbook.
        foreach (var ws in wb.WorksheetParts)
            if (ws.WorksheetCommentsPart?.Comments?.Authors is { } authors)
                foreach (var a in authors.Elements<Author>()) a.Text = "Author";
        _doc.PackageProperties.Creator = "";
        _doc.PackageProperties.LastModifiedBy = "";
        if (_doc.ExtendedFilePropertiesPart?.Properties?.Manager is { } m) m.Text = "";
        if (_doc.CustomFilePropertiesPart is { } custom) _doc.DeletePart(custom);
        if (_doc.ThumbnailPart is { } thumb) _doc.DeletePart(thumb);
    }

    private string BuildText()
    {
        var sb = new StringBuilder();
        _segments.Clear();
        _cells.Clear();
        var wb = _doc.WorkbookPart!;

        _sharedStrings.Clear();
        if (wb.SharedStringTablePart?.SharedStringTable is { } sst)
            foreach (var item in sst.Elements<SharedStringItem>())
                _sharedStrings.Add(SharedStringText(item));

        foreach (var sheet in wb.Workbook!.Sheets!.Elements<Sheet>())
        {
            if (sheet.Id?.Value is not string relId || wb.GetPartById(relId) is not WorksheetPart wsPart)
                continue;
            var sheetData = wsPart.Worksheet!.GetFirstChild<SheetData>();
            if (sheetData is null) continue;
            string sheetName = sheet.Name?.Value ?? "Sheet";

            int rowCounter = 0;
            foreach (var row in sheetData.Elements<Row>())
            {
                rowCounter = row.RowIndex?.Value is uint ri ? (int)ri : rowCounter + 1;
                int colCounter = 0;
                foreach (var cell in row.Elements<Cell>())
                {
                    colCounter = ColumnIndex(cell.CellReference?.Value) ?? colCounter + 1;
                    string value = CellText(cell);
                    if (value.Length == 0) continue;
                    var target = cell;
                    _segments.Add(new Segment(() => CellText(target), t => SetCellText(target, t), sb.Length, sb.Length + value.Length));
                    _cells.Add(new XlsxCellInfo(sheetName, rowCounter, colCounter, sb.Length, sb.Length + value.Length));
                    sb.Append(value).Append('\n');
                }
            }

            // Cell comments (notes): free text, listed as their own block after the sheet.
            if (wsPart.WorksheetCommentsPart?.Comments?.CommentList is { } list)
            {
                int n = 0;
                foreach (var comment in list.Elements<Comment>())
                {
                    var body = comment.CommentText;
                    if (body is null) continue;
                    string value = body.InnerText;
                    if (value.Trim().Length == 0) continue;
                    _segments.Add(new Segment(() => body.InnerText, t =>
                    {
                        body.RemoveAllChildren();
                        body.AppendChild(new Text(t) { Space = SpaceProcessingModeValues.Preserve });
                    }, sb.Length, sb.Length + value.Length));
                    _cells.Add(new XlsxCellInfo(sheetName + " (comments)", ++n, 1, sb.Length, sb.Length + value.Length));
                    sb.Append(value).Append('\n');
                }
            }
        }
        return sb.ToString();
    }

    private void ApplyOne(int start, int end, string placeholder)
    {
        var affected = _segments.Where(s => s.DocStart < end && s.DocEnd > start).ToList();
        if (affected.Count == 0) return;

        var first = affected[0];
        var last = affected[^1];

        string firstText = first.Get();
        string lastText = last.Get();

        int prefixLen = Math.Min(Math.Max(start - first.DocStart, 0), firstText.Length);
        int suffixStart = Math.Min(Math.Max(end - last.DocStart, 0), lastText.Length);

        string prefix = firstText[..prefixLen];
        string suffix = lastText[suffixStart..];

        first.Set(first == last ? prefix + placeholder + suffix : prefix + placeholder);
        for (int i = 1; i < affected.Count - 1; i++)
            affected[i].Set("");
        if (first != last)
            last.Set(suffix);
    }

    private string CellText(Cell cell)
    {
        if (cell.InlineString is { } ins) return ins.InnerText;
        string raw = cell.CellValue?.InnerText ?? "";
        if (cell.DataType?.Value == CellValues.SharedString)
            return int.TryParse(raw, out int idx) && idx >= 0 && idx < _sharedStrings.Count ? _sharedStrings[idx] : "";
        return raw;
    }

    private static string SharedStringText(SharedStringItem item)
    {
        if (item.Text is { } t) return t.Text ?? "";
        // Rich text: concatenate the runs (phonetic hints are deliberately excluded).
        return string.Concat(item.Elements<Run>().Select(r => r.Text?.Text ?? ""));
    }

    private static void SetCellText(Cell cell, string text)
    {
        cell.RemoveAllChildren<CellValue>();
        cell.RemoveAllChildren<InlineString>();
        cell.RemoveAllChildren<CellFormula>();
        cell.DataType = CellValues.InlineString;
        cell.AppendChild(new InlineString(new Text(text) { Space = SpaceProcessingModeValues.Preserve }));
    }

    /// <summary>"C7" → 3. Returns null when the reference is missing or malformed.</summary>
    private static int? ColumnIndex(string? cellReference)
    {
        if (string.IsNullOrEmpty(cellReference)) return null;
        int col = 0, i = 0;
        for (; i < cellReference!.Length && IsLetter(cellReference![i]); i++)
            col = col * 26 + (char.ToUpperInvariant(cellReference[i]) - 'A' + 1);
        return i == 0 ? null : col;
    }

    private static bool IsLetter(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    public void Dispose()
    {
        _doc.Dispose();
        _stream.Dispose();
    }
}
