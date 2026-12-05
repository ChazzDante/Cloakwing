using Cloakwing.Engine;

namespace Cloakwing.Document;

/// <summary>
/// Plugs Word and Excel into <see cref="ReviewDocument"/>. Call <see cref="Register"/> once at
/// start-up in any process that opens .docx or .xlsx files (the host, the command line, tests).
/// </summary>
public static class OfficeFormats
{
    public static void Register()
    {
        ReviewDocument.RegisterFormat(".docx", bytes => new DocxReviewDocument(new DocxTextEditor(bytes)));
        ReviewDocument.RegisterFormat(".xlsx", bytes => new XlsxReviewDocument(new XlsxTextEditor(bytes)));
    }

    private sealed class DocxReviewDocument : ReviewDocument
    {
        private readonly DocxTextEditor _editor;
        public DocxReviewDocument(DocxTextEditor editor)
            : base(editor.FullText, new[] { LineBlock("Document", editor.FullText) })
        {
            _editor = editor;
            Extension = ".docx";
        }
        public override IReadOnlyList<(int Start, int End)> HiddenRanges => _editor.HiddenRanges;
        public override string? SessionTag => _editor.SessionId;
        public override byte[] Apply(IReadOnlyList<Replacement> replacements) => Apply(replacements, null, true);
        public override byte[] Apply(IReadOnlyList<Replacement> replacements, string? sessionTag, bool scrub)
        {
            _editor.ApplyReplacements(replacements);
            return _editor.Save(sessionTag, scrub);
        }
        protected override void Dispose(bool disposing) { if (disposing) _editor.Dispose(); }
    }

    private sealed class XlsxReviewDocument : ReviewDocument
    {
        private readonly XlsxTextEditor _editor;
        public XlsxReviewDocument(XlsxTextEditor editor) : base(editor.FullText, Sheets(editor))
        {
            _editor = editor;
            Extension = ".xlsx";
        }
        private static IReadOnlyList<ReviewBlock> Sheets(XlsxTextEditor editor) =>
            editor.Cells.GroupBy(c => c.Sheet)
                  .Select(g => new ReviewBlock(g.Key, true, g.Select(c => new ReviewUnit(c.Row, c.Col, c.Start, c.End)).ToList()))
                  .ToList();
        public override string? SessionTag => _editor.SessionId;
        public override byte[] Apply(IReadOnlyList<Replacement> replacements) => Apply(replacements, null, true);
        public override byte[] Apply(IReadOnlyList<Replacement> replacements, string? sessionTag, bool scrub)
        {
            _editor.ApplyReplacements(replacements);
            return _editor.Save(sessionTag, scrub);
        }
        protected override void Dispose(bool disposing) { if (disposing) _editor.Dispose(); }
    }
}
