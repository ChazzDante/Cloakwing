using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Cloakwing.Document;

/// <summary>
/// Extracts text + structural context from an .xlsx workbook. The first non-empty row is treated as
/// the header row (column headers), and the first non-empty column as the row header, so each cell
/// carries its <see cref="StructuralContext.ColumnHeader"/> and <see cref="StructuralContext.RowHeader"/>.
/// </summary>
public sealed class XlsxStructuralExtractor : IStructuralExtractor
{
    public string Format => "xlsx";

    public StructuredDocument Extract(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = SpreadsheetDocument.Open(ms, false);
        var wbPart = doc.WorkbookPart ?? throw new InvalidDataException("Not a valid xlsx");
        var sharedStrings = ReadSharedStrings(wbPart);

        var sb = new StringBuilder();
        var spans = new List<StructuredSpan>();

        foreach (var sheet in wbPart.Workbook!.Sheets!.Elements<Sheet>())
        {
            var sheetName = sheet.Name?.Value ?? "";
            if (sheet.Id?.Value is not string relId || wbPart.GetPartById(relId) is not WorksheetPart wsPart)
                continue;

            var sheetData = wsPart.Worksheet!.GetFirstChild<SheetData>();
            if (sheetData is null) continue;

            // Read all cells into a (row, col) grid to resolve headers.
            var grid = new Dictionary<(uint Row, string Col), (string Value, string Type)>();
            uint headerRowIndex = 0;
            foreach (var row in sheetData.Elements<Row>())
            {
                uint r = row.RowIndex?.Value ?? 0;
                foreach (var cell in row.Elements<Cell>())
                {
                    var (col, _) = SplitCellRef(cell.CellReference?.Value);
                    if (col is null) continue;
                    var value = GetCellValue(cell, sharedStrings);
                    grid[(r, col)] = (value, GetCellType(cell));
                }
                if (headerRowIndex == 0 && grid.Any(kv => kv.Key.Row == r && kv.Value.Value.Length > 0))
                    headerRowIndex = r; // first non-empty row is the header row
            }

            foreach (var kv in grid.OrderBy(k => k.Key.Row).ThenBy(k => ColumnIndex(k.Key.Col)))
            {
                var (rowIdx, col) = kv.Key;
                var (value, type) = kv.Value;
                if (value.Length == 0) continue;

                string columnHeader = grid.TryGetValue((headerRowIndex, col), out var ch) && rowIdx != headerRowIndex ? ch.Value : "";
                string rowHeader = grid.TryGetValue((rowIdx, "A"), out var rh) && col != "A" ? rh.Value : "";

                int start = sb.Length;
                sb.Append(value).Append('\n');

                spans.Add(new StructuredSpan(start, start + value.Length, value, new StructuralContext
                {
                    Format = "xlsx",
                    SheetName = sheetName,
                    ColumnHeader = columnHeader,
                    RowHeader = rowHeader,
                    CellType = type,
                    IsTableCell = true,
                    IsHeaderRow = rowIdx == headerRowIndex,
                }));
            }
        }

        return new StructuredDocument(sb.ToString(), spans);
    }

    private static IReadOnlyList<string> ReadSharedStrings(WorkbookPart wbPart)
    {
        var list = new List<string>();
        if (wbPart.SharedStringTablePart?.SharedStringTable is { } sst)
            foreach (var item in sst.Elements<SharedStringItem>())
                list.Add(item.InnerText);
        return list;
    }

    private static string GetCellValue(Cell cell, IReadOnlyList<string> sharedStrings)
    {
        // cell.DataType.InnerText is the raw OOXML type: "s"=shared string, "str"=inline, "n"=number, ...
        if (cell.DataType?.InnerText == "s")
            return int.TryParse(cell.CellValue?.InnerText, out var idx) && idx < sharedStrings.Count ? sharedStrings[idx] : "";
        // Inline strings ("inlineStr") keep their text in an <is> child rather than in <v>.
        if (cell.InlineString is { } inline)
            return inline.InnerText;
        return cell.CellValue?.InnerText ?? "";
    }

    private static string GetCellType(Cell cell) => cell.DataType?.InnerText switch
    {
        "s" or "str" => "string",
        "n" => "number",
        "d" => "date",
        "b" => "boolean",
        "e" => "error",
        _ => "string"
    };

    private static (string? Col, uint Row) SplitCellRef(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return (null, 0);
        int i = 0;
        while (i < reference!.Length && char.IsLetter(reference[i])) i++;
        var col = reference[..i];
        uint row = i < reference.Length && uint.TryParse(reference[i..], out var r) ? r : 0;
        return (col, row);
    }

    private static int ColumnIndex(string col)
    {
        int result = 0;
        foreach (var c in col) result = result * 26 + (c - 'A' + 1);
        return result;
    }
}
