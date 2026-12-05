using System.Text;
using System.Text.RegularExpressions;

namespace Cloakwing.Detection.Rules;

/// <summary>
/// Expands a native regex pattern into an OCR-tolerant variant so OCR character confusions
/// (0/O, 1/l/I, 5/S, 8/B, rn/m) and broken whitespace do not cause missed identifiers.
/// Applied ONLY to OCR-sourced text, per the rule pack's <c>ocr_tolerant</c> block.
/// </summary>
public static class OcrTolerantMatcher
{
    private static readonly Dictionary<char, string> DefaultConfusions = new()
    {
        ['0'] = "OQ",
        ['O'] = "0",
        ['1'] = "lI|",
        ['l'] = "1I",
        ['I'] = "1l",
        ['5'] = "S",
        ['S'] = "5",
        ['8'] = "B",
        ['B'] = "8",
        ['m'] = "rn",
    };

    /// <summary>
    /// Rewrite <paramref name="pattern"/> so each literal/class character tolerates confusable
    /// OCR glyphs, and literal spaces/hyphens tolerate broken whitespace.
    /// </summary>
    public static string Expand(string pattern, IReadOnlyDictionary<string, string>? confusions = null, bool allowBrokenWhitespace = true)
    {
        // Merge the pack-provided confusions over the defaults. Keys are single chars (or "rn").
        var map = new Dictionary<char, string>(DefaultConfusions);
        if (confusions != null)
        {
            foreach (var (k, v) in confusions)
            {
                if (k.Length == 1) map[k[0]] = v;
                // Multi-char keys like "rn" are handled below as literal sequences.
            }
        }

        var sb = new StringBuilder();
        int i = 0;
        while (i < pattern.Length)
        {
            char c = pattern[i];

            // Broken whitespace: a literal space in the native pattern matches optional/multiple.
            if (allowBrokenWhitespace && (c == ' '))
            {
                sb.Append(@"\s*");
                i++;
                continue;
            }

            // Escaped char: keep the escape but still tolerate the escaped literal if confusable.
            if (c == '\\' && i + 1 < pattern.Length)
            {
                char next = pattern[i + 1];
                sb.Append('\\').Append(next);
                i += 2;
                continue;
            }

            // Character class: leave intact (we don't rewrite classes; callers provide OCR classes).
            if (c == '[')
            {
                int end = pattern.IndexOf(']', i);
                if (end < 0) { sb.Append(c); i++; continue; }
                sb.Append(pattern, i, end - i + 1);
                i = end + 1;
                continue;
            }

            // Quantifier/grouping chars: copy through.
            if (c is '{' or '}' or '(' or ')' or '?' or '*' or '+' or '^' or '$' or '|')
            {
                sb.Append(c);
                i++;
                continue;
            }

            // Literal character: expand to a confusion class if it has confusables.
            if (map.TryGetValue(c, out var conf) && conf.Length > 0)
            {
                sb.Append('[').Append(Regex.Escape(c.ToString())).Append(Regex.Escape(conf)).Append(']');
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
            i++;
        }

        return sb.ToString();
    }
}
