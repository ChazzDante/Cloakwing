using System.Text;
using System.Text.RegularExpressions;
using Cloakwing.Document;
using Cloakwing.Engine;

namespace Cloakwing.Detection;

/// <summary>
/// One row in the sidebar's list: every detection of the same type that is written the same way.
/// IDs group by character format (INCA1234 and INCA1235 are both XXXX####); words group by the
/// value itself, so every "John Smith" is one row; words under a spreadsheet header group by the
/// header, so a whole "Patient Name" column is one row.
/// </summary>
public sealed class PatternGroup
{
    public int Id { get; set; }
    public string Type { get; set; } = "";
    /// <summary>Character format for IDs ("XXXX####"), or "*" for groups keyed by value or header.</summary>
    public string Shape { get; set; } = "*";
    public string Example { get; set; } = "";
    /// <summary>Column/row header (spreadsheets) or the words just before the value (documents).</summary>
    public string Context { get; set; } = "";
    public bool IsHeader { get; set; }
    public List<int> Members { get; } = new();
    public bool Mask { get; set; }
    /// <summary>True when the default came from an earlier decision the user made.</summary>
    public bool Learned { get; set; }
}

public static class PatternGroups
{
    /// <summary>Letters become X, digits #, other characters stay: "INCA-1234" → "XXXX-####".</summary>
    public static string Shape(string value)
    {
        var chars = value.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            chars[i] = char.IsLetter(chars[i]) ? 'X' : char.IsDigit(chars[i]) ? '#' : char.IsWhiteSpace(chars[i]) ? ' ' : chars[i];
        return new string(chars);
    }

    /// <summary>Format for values with digits; "*" for plain words.</summary>
    public static string ShapeKey(string value) => value.Any(char.IsDigit) ? Shape(value) : "*";

    /// <summary>
    /// Once one ID of a format is flagged, flag every other value in the text written the same way:
    /// INCA1234 found means INCA1235 and INCA1236 are found too. Only specific formats spread (6+
    /// characters, 2+ letters, 3+ digits, no spaces), so plain numbers and dates sweep up nothing.
    /// </summary>
    public static IReadOnlyList<ResolvedDetection> Propagate(string text, IReadOnlyList<ResolvedDetection> detections)
    {
        var sorted = detections.OrderBy(d => d.Start).ToList();
        var added = new List<ResolvedDetection>();
        var done = new HashSet<string>(StringComparer.Ordinal);

        foreach (var d in detections)
        {
            string shape = Shape(d.Value);
            int letters = shape.Count(c => c == 'X'), digits = shape.Count(c => c == '#');
            if (shape.Length < 6 || letters < 2 || digits < 3 || shape.IndexOf(' ') >= 0 || !done.Add(d.EntityType + "|" + shape)) continue;

            var pattern = new StringBuilder(@"(?<![\p{L}\d])");
            foreach (char c in shape)
                pattern.Append(c == 'X' ? @"\p{L}" : c == '#' ? @"\d" : Regex.Escape(c.ToString()));
            pattern.Append(@"(?![\p{L}\d])");

            foreach (Match m in Regex.Matches(text, pattern.ToString(), RegexOptions.None, TimeSpan.FromSeconds(2)))
            {
                int start = m.Index, end = m.Index + m.Length;
                if (Overlaps(sorted, start, end) || added.Any(a => a.Start < end && start < a.End)) continue;
                added.Add(new ResolvedDetection
                {
                    EntityType = d.EntityType, Start = start, End = end, Value = m.Value,
                    Confidence = d.Confidence * 0.95, OcrConfidence = null, NeedsReview = d.NeedsReview,
                });
            }
        }
        return added.Count == 0 ? detections : detections.Concat(added).OrderBy(x => x.Start).ToList();
    }

    /// <summary>
    /// Every value in the text written like <paramref name="sample"/> (the text the user selected).
    /// Exact: same characters classes in the same lengths (INCA1234 → any XXXX####). Close: each run
    /// of letters or digits may be up to two characters shorter or longer and letters may be of any
    /// case, so INCA1234 also finds AB12345 and INCA-style IDs of nearby lengths; separators must
    /// match. A sample without digits (a word or phrase) finds that exact text, ignoring case.
    /// </summary>
    public static List<(int Start, int End)> FindSimilar(string text, string sample, bool close, int max = 5000, bool literal = false)
    {
        sample = sample.Trim();
        var found = new List<(int, int)>();
        if (sample.Length == 0 || sample.Length > 1000) return found;

        string pattern;
        if (literal || !sample.Any(char.IsDigit))
        {
            pattern = @"(?<![\p{L}\d])" + Regex.Escape(sample).Replace(@"\ ", @"\s+") + @"(?![\p{L}\d])";
        }
        else
        {
            var sb = new StringBuilder(@"(?<![\p{L}\d])");
            string shape = Shape(sample);
            int i = 0;
            while (i < shape.Length)
            {
                char c = shape[i];
                int run = 1;
                while (i + run < shape.Length && shape[i + run] == c) run++;
                string cls = c == 'X' ? @"\p{L}" : c == '#' ? @"\d" : c == ' ' ? @"\s" : Regex.Escape(c.ToString());
                if (c == 'X' || c == '#')
                    sb.Append(cls).Append(close ? "{" + Math.Max(1, run - 2) + "," + (run + 2) + "}" : "{" + run + "}");
                else
                    sb.Append(cls).Append("{" + run + "}");
                i += run;
            }
            sb.Append(@"(?![\p{L}\d])");
            pattern = sb.ToString();
        }

        foreach (Match m in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3)))
        {
            // A close match must still contain digits when the sample did (no plain words).
            if (sample.Any(char.IsDigit) && !m.Value.Any(char.IsDigit)) continue;
            found.Add((m.Index, m.Index + m.Length));
            if (found.Count >= max) break;
        }
        return found;
    }

    private static bool Overlaps(List<ResolvedDetection> sorted, int start, int end)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (sorted[mid].End <= start) lo = mid + 1; else hi = mid; }
        for (int i = Math.Max(0, lo - 1); i < sorted.Count && sorted[i].Start < end; i++)
            if (sorted[i].Start < end && start < sorted[i].End) return true;
        return false;
    }

    /// <summary>
    /// A specific ID format (6+ characters, 2+ letters, 3+ digits, no spaces), such as XXXX######:
    /// distinctive enough to find everywhere without a header or label.
    /// </summary>
    public static bool IsSpecificShape(string shape)
    {
        int letters = shape.Count(c => c == 'X'), digits = shape.Count(c => c == '#');
        return shape.Length >= 6 && letters >= 2 && digits >= 3 && shape.IndexOf(' ') < 0;
    }

    /// <summary>Every whole token written in <paramref name="shape"/> ("XXXX-####" finds INCA-1234).</summary>
    public static Regex ShapeRegex(string shape)
    {
        var pattern = new StringBuilder(@"(?<![\p{L}\d])");
        foreach (char c in shape)
            pattern.Append(c == 'X' ? @"\p{L}" : c == '#' ? @"\d" : c == ' ' ? @"\s" : Regex.Escape(c.ToString()));
        pattern.Append(@"(?![\p{L}\d])");
        return new Regex(pattern.ToString(), RegexOptions.None, TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Where a position sits, as the grouping sees it: the header of its spreadsheet cell
    /// (IsHeader = true; "" for a header cell itself), or the words just before it in a document.
    /// </summary>
    public static Func<int, (string Context, bool IsHeader)> ContextFinder(ReviewDocument doc, IReadOnlyList<ReviewDetection> detections)
    {
        var lookup = new ContextLookup(doc, detections);
        return lookup.ContextFor;
    }

    /// <summary>Group the detections and give each group its context (header or preceding words).</summary>
    public static List<PatternGroup> Build(ReviewDocument doc, IReadOnlyList<ReviewDetection> detections)
    {
        var lookup = new ContextLookup(doc, detections);
        var groups = new List<PatternGroup>();
        var byKey = new Dictionary<string, PatternGroup>(StringComparer.Ordinal);

        for (int i = 0; i < detections.Count; i++)
        {
            var d = detections[i].Detection;
            var (ctx, isHeader) = lookup.ContextFor(d.Start);
            bool hasDigit = d.Value.Any(char.IsDigit);
            string key = isHeader && ctx.Length > 0 && !hasDigit
                ? d.EntityType + "|header:" + ctx.ToLowerInvariant()
                : d.EntityType + "|" + (hasDigit ? Shape(d.Value) : d.Value.Trim().ToLowerInvariant());

            if (!byKey.TryGetValue(key, out var g))
            {
                g = new PatternGroup
                {
                    Id = groups.Count, Type = d.EntityType, Shape = ShapeKey(d.Value), Example = d.Value.Trim(),
                    Context = ctx, IsHeader = isHeader,
                };
                groups.Add(g);
                byKey[key] = g;
            }
            g.Members.Add(i);
            if (detections[i].MaskByDefault) g.Mask = true;   // one masked member masks the group
        }
        return groups;
    }

    /// <summary>
    /// The header of a spreadsheet cell (first row or first column, whichever holds the labels) or,
    /// in a document, the up-to-three words just before a value on the same line.
    /// </summary>
    private sealed class ContextLookup
    {
        private readonly ReviewDocument _doc;
        private readonly Dictionary<ReviewBlock, bool> _across = new();
        private readonly Dictionary<ReviewBlock, TableLayout> _layouts = new();
        private readonly List<ResolvedDetection> _sorted;

        public ContextLookup(ReviewDocument doc, IReadOnlyList<ReviewDetection> detections)
        {
            _doc = doc;
            _sorted = detections.Select(r => r.Detection).OrderBy(d => d.Start).ToList();
        }

        public (string Context, bool IsHeader) ContextFor(int start)
        {
            string text = _doc.FullText;
            foreach (var block in _doc.Blocks)
            {
                if (!block.Tabular || block.Units.Count == 0) continue;
                var unit = FindUnit(block.Units, start);
                if (unit is null) continue;

                // The header row the masking found (a banner or title above it is skipped); a
                // label | value sheet has its labels down the first column.
                if (!_layouts.TryGetValue(block, out var layout))
                    _layouts[block] = layout = TableAnalyzer.Layout(text, block, _sorted);
                ReviewUnit? header;
                if (layout.HeaderRow > 0)
                    header = unit.Row > layout.HeaderRow
                        ? block.Units.FirstOrDefault(u => u.Row == layout.HeaderRow && u.Col == unit.Col)
                        : null;
                else if (layout.LabelValue)
                    header = block.Units.Where(u => u.Row == unit.Row && u.End > u.Start).OrderBy(u => u.Col).FirstOrDefault();
                else
                {
                    if (!_across.TryGetValue(block, out bool across))
                        _across[block] = across = DetectionGrouper.HeadersRunAcross(text, block, _sorted);
                    int headerRow = block.Units.Min(u => u.Row), headerCol = block.Units.Min(u => u.Col);
                    header = block.Units.FirstOrDefault(u => across ? u.Row == headerRow && u.Col == unit.Col
                                                                    : u.Col == headerCol && u.Row == unit.Row);
                }
                if (header is null || header == unit) return ("", true);
                return (Clean(text.Substring(header.Start, header.End - header.Start)), true);
            }

            int lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
            var words = Regex.Matches(text.Substring(lineStart, start - lineStart), @"\p{L}{2,}")
                             .Cast<Match>().Select(m => m.Value.ToLowerInvariant()).ToList();
            return (string.Join(" ", words.Skip(Math.Max(0, words.Count - 3))), false);
        }

        private static ReviewUnit? FindUnit(IReadOnlyList<ReviewUnit> units, int offset)
        {
            int lo = 0, hi = units.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (units[mid].End < offset) lo = mid + 1;
                else if (units[mid].Start > offset) hi = mid - 1;
                else return units[mid];
            }
            return null;
        }

        private static string Clean(string header)
        {
            string h = Regex.Replace(header.Trim(), @"\s+", " ");
            return h.Length > 40 ? h.Substring(0, 40) : h;
        }
    }
}
