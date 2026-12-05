using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Cloakwing.Engine;

namespace Cloakwing.Document;

/// <summary>
/// Maps the text of a .docx back to its runs so masked placeholders can be written into the
/// document without breaking formatting.
///
/// Covered: the body, tables, headers, footers, footnotes, endnotes and comments; runs inside
/// hyperlinks, content controls, text boxes and tracked insertions; tracked deletions (the deleted
/// text is still in the file); field codes (a mailto: link); tabs and line breaks. On save the
/// author names on comments and tracked changes, the document properties, hyperlink targets that
/// hold a masked value, and the preview thumbnail are cleared.
/// </summary>
public sealed class DocxTextEditor : IDisposable
{
    private readonly WordprocessingDocument _doc;
    private readonly MemoryStream _stream;
    private readonly List<Segment> _segments = new();
    private readonly List<(int Start, int End)> _hidden = new();
    private readonly HashSet<string> _maskedValues = new(StringComparer.Ordinal);
    private bool _closed;

    private enum RunKind { Text, Deleted, FieldCode }
    private sealed record Segment(Run Run, RunKind Kind, int DocStart, int DocEnd);

    public DocxTextEditor(byte[] bytes)
    {
        _stream = new MemoryStream();
        _stream.Write(bytes, 0, bytes.Length);
        _stream.Position = 0;
        _doc = WordprocessingDocument.Open(_stream, true);
        FullText = BuildText();
        SessionId = SessionTag.Read(_doc.CustomFilePropertiesPart);
    }

    public string FullText { get; }

    /// <summary>The masking session recorded in a masked copy, or null.</summary>
    public string? SessionId { get; }

    /// <summary>
    /// Parts of <see cref="FullText"/> Word does not show on the page: field codes (a hyperlink's
    /// address, PAGEREF, MERGEFIELD ...), in order. The sidebar uses them to line a selection up.
    /// </summary>
    public IReadOnlyList<(int Start, int End)> HiddenRanges => _hidden;

    /// <summary>Write placeholders back into the runs for the given original-offset replacements.</summary>
    public void ApplyReplacements(IEnumerable<Replacement> replacements)
    {
        // Right-to-left so offsets into the source text stay valid while runs are rewritten.
        foreach (var r in replacements.OrderByDescending(x => x.Start))
        {
            if (r.Start >= 0 && r.End <= FullText.Length && r.End > r.Start)
                _maskedValues.Add(FullText.Substring(r.Start, r.End - r.Start));
            ApplyOne(r.Start, r.End, r.Placeholder);
        }
    }

    /// <summary>
    /// Save. A masked copy is scrubbed (authors, properties, thumbnail, link targets holding a masked
    /// value) and tagged with its session; a restored copy is written as it is.
    /// </summary>
    public byte[] Save(string? sessionId = null, bool scrub = true)
    {
        if (!_closed)
        {
            if (scrub) ScrubMetadata();
            if (sessionId is not null)
                SessionTag.Write(() => _doc.CustomFilePropertiesPart, () => _doc.AddCustomFilePropertiesPart(), sessionId);
            else if (!scrub)
                SessionTag.Remove(_doc.CustomFilePropertiesPart);
            _doc.Save();
            _closed = true;
        }
        return _stream.ToArray();
    }

    // ---------------------------------------------------------------------------------------------
    // Reading
    // ---------------------------------------------------------------------------------------------

    private IEnumerable<OpenXmlPartRootElement> Roots()
    {
        var main = _doc.MainDocumentPart!;
        if (main.Document is { } d) yield return d;
        foreach (var h in main.HeaderParts) if (h.Header is { } x) yield return x;
        foreach (var f in main.FooterParts) if (f.Footer is { } x) yield return x;
        if (main.FootnotesPart?.Footnotes is { } fn) yield return fn;
        if (main.EndnotesPart?.Endnotes is { } en) yield return en;
        if (main.WordprocessingCommentsPart?.Comments is { } c) yield return c;
    }

    private string BuildText()
    {
        var sb = new StringBuilder();
        _segments.Clear();
        foreach (var root in Roots())
        {
            foreach (var p in root.Descendants<Paragraph>())
            {
                foreach (var run in p.Descendants<Run>())
                {
                    // A text box sits inside a paragraph and has paragraphs of its own: each run
                    // belongs to its nearest paragraph only.
                    if (!ReferenceEquals(run.Ancestors<Paragraph>().FirstOrDefault(), p)) continue;
                    string text = RunText(run, out var kind);
                    if (text.Length == 0) continue;
                    _segments.Add(new Segment(run, kind, sb.Length, sb.Length + text.Length));
                    if (kind == RunKind.FieldCode)
                    {
                        if (_hidden.Count > 0 && _hidden[_hidden.Count - 1].End == sb.Length)
                            _hidden[_hidden.Count - 1] = (_hidden[_hidden.Count - 1].Start, sb.Length + text.Length);
                        else
                            _hidden.Add((sb.Length, sb.Length + text.Length));
                    }
                    sb.Append(text);
                }
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>The run's text as it reads on the page: tabs and line breaks included.</summary>
    private static string RunText(Run run, out RunKind kind)
    {
        kind = RunKind.Text;
        var sb = new StringBuilder();
        foreach (var child in run.ChildElements)
        {
            switch (child)
            {
                case DeletedText dt: kind = RunKind.Deleted; sb.Append(dt.Text); break;
                case FieldCode fc: kind = RunKind.FieldCode; sb.Append(fc.Text); break;
                case Text t: sb.Append(t.Text); break;
                case TabChar: sb.Append('\t'); break;
                case CarriageReturn: sb.Append('\n'); break;
                case NoBreakHyphen: sb.Append('-'); break;
                case Break b when IsLineBreak(b): sb.Append('\n'); break;
            }
        }
        return sb.ToString();
    }

    private static bool IsLineBreak(Break b) => b.Type is null || b.Type.Value == BreakValues.TextWrapping;

    private static bool IsTextLike(OpenXmlElement child) =>
        child is Text or DeletedText or FieldCode or TabChar or CarriageReturn or NoBreakHyphen ||
        (child is Break b && IsLineBreak(b));

    // ---------------------------------------------------------------------------------------------
    // Writing
    // ---------------------------------------------------------------------------------------------

    private void ApplyOne(int start, int end, string placeholder)
    {
        var affected = _segments.Where(s => s.DocStart < end && s.DocEnd > start).ToList();
        if (affected.Count == 0) return;

        // The placeholder goes where it will be seen: the first run of shown text, not a field code
        // or deleted text (a placeholder inside a hyperlink's code never appears on the page).
        var holder = affected.FirstOrDefault(s => s.Kind == RunKind.Text) ?? affected[0];
        foreach (var segment in affected)
        {
            // Keep what lies outside [start, end) in each run; the rest is replaced.
            string text = RunText(segment.Run, out _);
            int cut = Math.Min(Math.Max(start - segment.DocStart, 0), text.Length);
            int resume = Math.Min(Math.Max(end - segment.DocStart, 0), text.Length);
            SetRunText(segment, text.Substring(0, cut) + (ReferenceEquals(segment, holder) ? placeholder : "") + text.Substring(resume));
        }
    }

    /// <summary>Replace the run's text, keeping its formatting, tabs and line breaks in order.</summary>
    private static void SetRunText(Segment segment, string text)
    {
        var run = segment.Run;
        foreach (var child in run.ChildElements.ToList())
            if (IsTextLike(child)) child.Remove();

        // New content goes right after the run properties, ahead of anything else in the run.
        OpenXmlElement? after = run.GetFirstChild<RunProperties>();
        void Insert(OpenXmlElement el)
        {
            if (after is null) run.PrependChild(el); else run.InsertAfter(el, after);
            after = el;
        }

        var chunk = new StringBuilder();
        void Flush()
        {
            if (chunk.Length == 0) return;
            string s = chunk.ToString();
            chunk.Clear();
            switch (segment.Kind)
            {
                case RunKind.Deleted: Insert(new DeletedText(s) { Space = SpaceProcessingModeValues.Preserve }); break;
                case RunKind.FieldCode: Insert(new FieldCode(s) { Space = SpaceProcessingModeValues.Preserve }); break;
                default: Insert(new Text(s) { Space = SpaceProcessingModeValues.Preserve }); break;
            }
        }

        foreach (char c in text)
        {
            if (c == '\t') { Flush(); Insert(new TabChar()); }
            else if (c == '\n') { Flush(); Insert(new Break()); }
            else chunk.Append(c);
        }
        Flush();
    }

    // ---------------------------------------------------------------------------------------------
    // Metadata
    // ---------------------------------------------------------------------------------------------

    private void ScrubMetadata()
    {
        // Author names and initials on comments and tracked changes.
        foreach (var root in Roots())
            foreach (var el in root.Descendants())
            {
                if (!el.HasAttributes) continue;
                foreach (var a in el.GetAttributes().ToList())
                {
                    if (a.LocalName == "author") el.SetAttribute(new OpenXmlAttribute(a.Prefix, a.LocalName, a.NamespaceUri, "Author"));
                    else if (a.LocalName == "initials") el.SetAttribute(new OpenXmlAttribute(a.Prefix, a.LocalName, a.NamespaceUri, "A"));
                }
            }

        // Document properties: who wrote it, and any field that holds a masked value.
        var props = _doc.PackageProperties;
        props.Creator = "";
        props.LastModifiedBy = "";
        if (HoldsMasked(props.Title)) props.Title = "";
        if (HoldsMasked(props.Subject)) props.Subject = "";
        if (HoldsMasked(props.Description)) props.Description = "";
        if (HoldsMasked(props.Keywords)) props.Keywords = "";
        if (HoldsMasked(props.Category)) props.Category = "";
        if (_doc.ExtendedFilePropertiesPart?.Properties is { } app)
        {
            if (app.Manager is { } m) m.Text = "";
            if (app.Company is { } c && HoldsMasked(c.Text)) c.Text = "";
        }
        if (_doc.CustomFilePropertiesPart is { } custom) _doc.DeletePart(custom);

        // The preview image shows the first page as it was.
        if (_doc.ThumbnailPart is { } thumb) _doc.DeletePart(thumb);

        // Link targets (mailto:jane@..., a URL with a name in it).
        var parts = new List<OpenXmlPart> { _doc.MainDocumentPart! };
        parts.AddRange(_doc.MainDocumentPart!.HeaderParts);
        parts.AddRange(_doc.MainDocumentPart!.FooterParts);
        foreach (var part in parts)
            foreach (var link in part.HyperlinkRelationships.ToList())
            {
                string target = Uri.UnescapeDataString(link.Uri.OriginalString);
                if (!target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) && !HoldsMasked(target)) continue;
                string id = link.Id;
                part.DeleteReferenceRelationship(link);
                part.AddHyperlinkRelationship(new Uri("https://masked.invalid/"), true, id);
            }
    }

    private bool HoldsMasked(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (string v in _maskedValues)
            if (v.Length >= 4 && value!.IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    public void Dispose()
    {
        _doc.Dispose();
        _stream.Dispose();
    }
}
