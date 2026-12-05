using System.Text;
using Cloakwing.Engine;

namespace Cloakwing.Document;

/// <summary>One reviewable unit of text: a spreadsheet/CSV cell, or a line of a text document.</summary>
/// <param name="Row">1-based row (table) or line number (text).</param>
/// <param name="Col">1-based column for tables; 0 for text lines.</param>
public sealed record ReviewUnit(int Row, int Col, int Start, int End);

/// <summary>A sheet/table (tabular) or a run of lines (not tabular) shown as one block in review.</summary>
public sealed record ReviewBlock(string Name, bool Tabular, IReadOnlyList<ReviewUnit> Units);

/// <summary>
/// An opened document prepared for interactive review: its canonical text, the block/cell/line
/// layout of that text, and the ability to write placeholder replacements back into the original
/// file format. All offsets are into <see cref="FullText"/>.
/// </summary>
public class ReviewDocument : IDisposable
{
    private static readonly string[] TextExtensions = { ".csv", ".tsv", ".txt", ".md" };

    // Formats that need a library the core does not carry (Word, Excel) are plugged in by the
    // host: Sa.Documents registers ".docx" and ".xlsx". The core alone reads text formats.
    private static readonly Dictionary<string, Func<byte[], ReviewDocument>> Formats =
        new Dictionary<string, Func<byte[], ReviewDocument>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Add a file format. Called once at start-up by the assembly that implements it.</summary>
    public static void RegisterFormat(string extension, Func<byte[], ReviewDocument> open)
    {
        lock (Formats) Formats[extension] = open;
    }

    public static IReadOnlyList<string> SupportedExtensions
    {
        get { lock (Formats) return Formats.Keys.Select(k => k.ToLowerInvariant()).OrderBy(k => k).Concat(TextExtensions).ToList(); }
    }

    public string FullText { get; }
    /// <summary>File extension the document was opened as (".docx", ".xlsx", ".txt", ...).</summary>
    public string Extension { get; protected set; } = ".txt";
    private TextEncodingInfo? _encoding;
    public IReadOnlyList<ReviewBlock> Blocks { get; }

    /// <summary>
    /// Parts of <see cref="FullText"/> the document holds but does not show (Word field codes), in
    /// order. The Office sidebar skips them when it lines up a selection with the text.
    /// </summary>
    public virtual IReadOnlyList<(int Start, int End)> HiddenRanges => Array.Empty<(int Start, int End)>();

    protected ReviewDocument(string fullText, IReadOnlyList<ReviewBlock> blocks)
    {
        FullText = fullText;
        Blocks = blocks;
    }

    public static bool IsSupported(string extension) =>
        SupportedExtensions.Contains(extension.ToLowerInvariant());

    public static ReviewDocument Open(byte[] bytes, string extension)
    {
        Func<byte[], ReviewDocument>? plugged;
        lock (Formats) Formats.TryGetValue(extension, out plugged);
        if (plugged != null) return plugged(bytes);

        switch (extension.ToLowerInvariant())
        {
            case ".docx":
            case ".xlsx":
                throw new NotSupportedException(
                    $"'{extension}' files need the document library (Sa.Documents), which is not loaded here.");
            case ".csv":
            case ".tsv":
            {
                string text = TextFileCodec.Decode(bytes, out var enc);
                char delimiter = extension.Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
                return new ReviewDocument(text, new[] { new ReviewBlock("Table", true, ParseDelimited(text, delimiter)) }) { Extension = extension.ToLowerInvariant(), _encoding = enc };
            }
            default:
            {
                string text = TextFileCodec.Decode(bytes, out var enc);
                return new ReviewDocument(text, new[] { LineBlock("Document", text) }) { Extension = extension.ToLowerInvariant(), _encoding = enc };
            }
        }
    }

    /// <summary>
    /// Pasted text. When it is delimited data (copied from a CSV file or from Excel) it is read as
    /// a table so the column logic applies; otherwise as lines of text.
    /// </summary>
    public static ReviewDocument FromText(string text)
    {
        char? delimiter = SniffDelimiter(text);
        if (delimiter is char d)
            return new(text, new[] { new ReviewBlock("Pasted table", true, ParseDelimited(text, d)) });
        return new(text, new[] { LineBlock("Pasted text", text) });
    }

    /// <summary>Text the caller already split into units (cells or lines); offsets are into <paramref name="fullText"/>.</summary>
    public static ReviewDocument FromBlocks(string fullText, IReadOnlyList<ReviewBlock> blocks) => new(fullText, blocks);

    /// <summary>True when any block of the document is a table.</summary>
    public bool HasTables => Blocks.Any(b => b.Tabular);

    /// <summary>
    /// The delimiter of pasted tabular text, or null when the text is prose. A table needs at
    /// least three lines, and most lines must split into the same number (two or more) of fields.
    /// Tab is tried first (Excel copies cells tab-separated), then comma, semicolon and pipe.
    /// </summary>
    public static char? SniffDelimiter(string text)
    {
        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length > 0) lines.Add(line);
            if (lines.Count >= 200) break;
        }
        if (lines.Count < 3) return null;

        foreach (char d in new[] { '\t', ',', ';', '|' })
        {
            var counts = lines.Select(l => CountFields(l, d)).ToList();
            int mode = counts.Where(c => c >= 2).GroupBy(c => c).OrderByDescending(g => g.Count())
                             .ThenByDescending(g => g.Key).Select(g => g.Key).FirstOrDefault();
            if (mode < 2) continue;
            int same = counts.Count(c => c == mode);
            // Commas also occur in prose: ask for more columns or near-perfect regularity there.
            double need = d == ',' && mode < 4 ? 0.95 : 0.8;
            if (same >= 3 && same >= lines.Count * need) return d;
        }
        return null;
    }

    private static int CountFields(string line, char delimiter)
    {
        int fields = 1;
        bool quoted = false;
        foreach (char c in line)
        {
            if (c == '"') quoted = !quoted;
            else if (c == delimiter && !quoted) fields++;
        }
        return fields;
    }

    /// <summary>The masking session a masked Word or Excel copy records about itself, or null.</summary>
    public virtual string? SessionTag => null;

    /// <summary>
    /// Write the replacements back. A masked copy (<paramref name="scrub"/>) has its metadata
    /// cleaned and, for Word and Excel, records <paramref name="sessionTag"/>; a restored copy is
    /// written as it is. Plain text has neither.
    /// </summary>
    public virtual byte[] Apply(IReadOnlyList<Replacement> replacements, string? sessionTag, bool scrub) =>
        Apply(replacements);

    /// <summary>Write the replacements back into the source format and return the masked bytes.</summary>
    public virtual byte[] Apply(IReadOnlyList<Replacement> replacements)
    {
        string masked = ApplyToText(FullText, replacements);
        // Write the copy in the encoding the original used (ANSI, UTF-16, UTF-8 with or without BOM).
        return _encoding is null ? Encoding.UTF8.GetBytes(masked) : TextFileCodec.Encode(masked, _encoding);
    }

    public static string ApplyToText(string text, IEnumerable<Replacement> replacements)
    {
        // Single left-to-right pass (editing in place is quadratic on large files).
        var sb = new StringBuilder(text.Length);
        int pos = 0;
        foreach (var r in replacements.OrderBy(x => x.Start))
        {
            if (r.Start < pos) continue;
            sb.Append(text, pos, r.Start - pos).Append(r.Placeholder);
            pos = r.End;
        }
        sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    protected static ReviewBlock LineBlock(string name, string text)
    {
        var units = new List<ReviewUnit>();
        int line = 1, start = 0;
        if (text.Length > 0 && text[0] == '﻿') start = 1; // skip a UTF-8 byte-order mark
        for (int i = start; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != '\n') continue;
            int end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            if (end > start) units.Add(new ReviewUnit(line, 0, start, end));
            line++;
            start = i + 1;
        }
        return new ReviewBlock(name, false, units);
    }

    /// <summary>
    /// Minimal RFC-4180 reader that records each field's offsets. For a quoted field the offsets
    /// cover the content between the quotes, so a replacement leaves the quoting intact.
    /// </summary>
    private static List<ReviewUnit> ParseDelimited(string text, char delimiter)
    {
        var units = new List<ReviewUnit>();
        int i = text.Length > 0 && text[0] == '﻿' ? 1 : 0;
        int row = 1, col = 1, n = text.Length;
        while (i < n)
        {
            int start, end;
            if (text[i] == '"')
            {
                start = ++i;
                while (i < n)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < n && text[i + 1] == '"') { i += 2; continue; }
                        break;
                    }
                    i++;
                }
                end = i;
                if (i < n) i++; // closing quote
                while (i < n && text[i] != delimiter && text[i] != '\n' && text[i] != '\r') i++; // stray text
            }
            else
            {
                start = i;
                while (i < n && text[i] != delimiter && text[i] != '\n' && text[i] != '\r') i++;
                end = i;
            }

            if (end > start) units.Add(new ReviewUnit(row, col, start, end));

            if (i < n && text[i] == delimiter) { i++; col++; continue; }
            if (i < n && text[i] == '\r') i++;
            if (i < n && text[i] == '\n') i++;
            row++;
            col = 1;
        }
        return units;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}
