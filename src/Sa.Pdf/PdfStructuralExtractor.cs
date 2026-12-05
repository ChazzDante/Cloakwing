using System.Text;
using UglyToad.PdfPig;

namespace Cloakwing.Document;

/// <summary>
/// Extracts text + page-location context from a PDF: for each word, its page number and normalized
/// position (x left, y top). Used by the decision layer to learn "ignore text in the footer" or
/// "mask everything in the top-right block" style preferences.
/// </summary>
public sealed class PdfStructuralExtractor : IStructuralExtractor
{
    public string Format => "pdf";

    public StructuredDocument Extract(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = PdfDocument.Open(ms);

        var sb = new StringBuilder();
        var spans = new List<StructuredSpan>();

        foreach (var page in doc.GetPages())
        {
            double width = page.Width > 0 ? page.Width : 1;
            double height = page.Height > 0 ? page.Height : 1;

            foreach (var word in page.GetWords())
            {
                string text = word.Text;
                if (string.IsNullOrWhiteSpace(text)) continue;

                int start = sb.Length;
                sb.Append(text).Append(' ');
                int end = start + text.Length;

                spans.Add(new StructuredSpan(start, end, text, new StructuralContext
                {
                    Format = "pdf",
                    PageNumber = page.Number,
                    PositionX = word.BoundingBox.Left / width,
                    PositionY = word.BoundingBox.Top / height,
                }));
            }

            if (spans.Count > 0 && sb.Length > 0 && sb[^1] == ' ') sb.Length--; // trim trailing space
        }

        return new StructuredDocument(sb.ToString(), spans);
    }
}
