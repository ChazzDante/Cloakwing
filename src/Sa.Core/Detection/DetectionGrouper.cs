using System.Text.RegularExpressions;
using Cloakwing.Document;

namespace Cloakwing.Detection;

/// <summary>
/// Turns many small detections into fewer, larger masked items.
///
/// Word documents: detections that follow each other with only spaces or commas between them are
/// merged into one item, and titles/credentials next to a name are pulled in, so
/// "Dr. Mark Spielberg MD PhD" becomes a single PERSON instead of three fragments.
///
/// Excel sheets: when a column (or a row, if the sheet's headers run down the first column) holds
/// sensitive data, every cell of that array is masked as a whole and named after its header, so a
/// "DOB" column yields [DOB_1], [DOB_2], ... rather than a mix of partial hits.
/// </summary>
public static class DetectionGrouper
{
    // Name-like types produced by the language model; these may merge with each other.
    private static readonly HashSet<string> NameLike = new(StringComparer.Ordinal) { "PERSON", "ORG", "LOC", "MISC" };

    // Titles before a name and credentials after it. Compared case-insensitively, dots ignored.
    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
    {
        "dr", "mr", "mrs", "ms", "miss", "prof", "professor", "sir", "madam", "rev", "hon", "capt", "lt", "sgt",
    };
    private static readonly HashSet<string> Credentials = new(StringComparer.OrdinalIgnoreCase)
    {
        "md", "phd", "do", "rn", "np", "pa", "dds", "dmd", "dvm", "pharmd", "mph", "mba", "msc", "ms", "ma", "bs", "ba",
        "jr", "sr", "ii", "iii", "iv", "esq", "facs", "facp", "mbbs", "dnp", "lpn", "cna", "rph", "od", "dpm", "pdh",
    };

    // Headers that mark an array as sensitive on their own, whatever the cells look like.
    private static readonly string[] SensitiveHeaders =
    {
        "name", "patient", "subject", "participant", "dob", "birth", "ssn", "social", "mrn", "medical record",
        "phone", "mobile", "fax", "email", "e-mail", "address", "street", "zip", "postal", "passport", "license",
        "licence", "insurance", "member id", "account", "physician", "doctor", "investigator", "analyst",
        "operator", "technician", "contact", "guardian", "next of kin",
    };

    // =============================================================================================
    // Word: merge runs of detections
    // =============================================================================================

    /// <summary>
    /// Merge detections separated only by spaces or commas, and absorb titles/credentials around
    /// names. Detections of unrelated identifier types (an SSN next to a date) stay separate so the
    /// masked text still says what kind of value was there.
    /// </summary>
    public static IReadOnlyList<ResolvedDetection> GroupRuns(string text, IReadOnlyList<ResolvedDetection> detections,
                                                             TablePlan? plan = null)
    {
        var sorted = detections.OrderBy(d => d.Start).ToList();
        var result = new List<ResolvedDetection>();
        if (plan != null)
        {
            // Cells the table logic settled are final; only the rest is merged.
            var settled = sorted.Where(d => plan.IsSettled(d.Start, d.End)).ToList();
            var open = sorted.Where(d => !plan.IsSettled(d.Start, d.End)).ToList();
            return settled.Concat(GroupRuns(text, open)).OrderBy(d => d.Start).ToList();
        }

        int i = 0;
        while (i < sorted.Count)
        {
            var group = new List<ResolvedDetection> { sorted[i] };
            int end = sorted[i].End;
            int j = i + 1;
            while (j < sorted.Count && CanJoin(text, end, sorted[j], group))
            {
                group.Add(sorted[j]);
                end = Math.Max(end, sorted[j].End);
                j++;
            }

            int start = group[0].Start;
            bool isPerson = group.Any(g => g.EntityType == "PERSON");
            if (isPerson)
            {
                start = ExtendLeftOverTitles(text, start, result.Count > 0 ? result[^1].End : 0);
                end = ExtendRightOverCredentials(text, end, j < sorted.Count ? sorted[j].Start : text.Length);
            }

            if (group.Count == 1 && start == group[0].Start && end == group[0].End)
            {
                result.Add(group[0]);
            }
            else
            {
                result.Add(new ResolvedDetection
                {
                    EntityType = GroupType(group),
                    Start = start,
                    End = end,
                    Value = text[start..end],
                    Confidence = group.Max(g => g.Confidence),
                    OcrConfidence = group[0].OcrConfidence,
                    // One confident member is enough to mask the whole run.
                    NeedsReview = group.All(g => g.NeedsReview),
                    Evidence = group.SelectMany(g => g.Evidence).ToList(),
                });
            }
            i = j;
        }
        return result;
    }

    private static bool CanJoin(string text, int previousEnd, ResolvedDetection next, List<ResolvedDetection> group)
    {
        if (next.Start < previousEnd) return false;
        if (!IsSoftGap(text, previousEnd, next.Start)) return false;

        // Same type always joins; name-like types join each other ("Mark" + "Spielberg Clinic").
        bool nextNameLike = NameLike.Contains(next.EntityType);
        return group.Any(g => g.EntityType == next.EntityType) ||
               (nextNameLike && group.Any(g => NameLike.Contains(g.EntityType)));
    }

    /// <summary>Only spaces, tabs and commas (at most a few characters) and no line break.</summary>
    private static bool IsSoftGap(string text, int from, int to)
    {
        if (to - from > 4) return false;
        for (int k = from; k < to; k++)
        {
            char c = text[k];
            if (c != ' ' && c != '\t' && c != ',' && c != ' ') return false;
        }
        return true;
    }

    private static string GroupType(List<ResolvedDetection> group)
    {
        foreach (var preferred in new[] { "PERSON", "ORG", "LOC" })
            if (group.Any(g => g.EntityType == preferred)) return preferred;
        return group.OrderByDescending(g => g.End - g.Start).First().EntityType;
    }

    private static int ExtendLeftOverTitles(string text, int start, int limit)
    {
        // Look at the word just before the name: "Dr. " / "Prof " / "Mrs. ".
        var m = Regex.Match(text[limit..start], @"([A-Za-z]{2,9})\.?[ \t ]{1,2}$");
        if (m.Success && Titles.Contains(m.Groups[1].Value)) return limit + m.Index;
        return start;
    }

    private static int ExtendRightOverCredentials(string text, int end, int limit)
    {
        // Absorb any run of credentials after the name: " MD", ", PhD", " M.D., Ph.D.".
        int pos = end;
        while (pos < limit)
        {
            var m = Regex.Match(text[pos..limit], @"^[ \t ]*,?[ \t ]*((?:[A-Za-z]\.?){2,7})(?![A-Za-z])");
            if (!m.Success) break;
            string word = m.Groups[1].Value.Replace(".", "");
            if (!Credentials.Contains(word)) break;
            pos += m.Length;
        }
        return pos;
    }

    // =============================================================================================
    // Excel: mask whole columns (or rows) under a sensitive header
    // =============================================================================================

    /// <summary>
    /// For each sheet, decide whether headers run across the first row or down the first column, then
    /// replace the detections in every sensitive array with one whole-cell item per cell, typed
    /// after the header. Arrays that are not sensitive keep their individual detections.
    /// </summary>
    public static IReadOnlyList<ResolvedDetection> GroupArrays(ReviewDocument doc, IReadOnlyList<ResolvedDetection> detections)
    {
        return TableAnalyzer.Apply(doc.FullText, doc.Blocks, detections, out _);
    }

    private static IReadOnlyList<ResolvedDetection> GroupArraysLegacy(ReviewDocument doc, IReadOnlyList<ResolvedDetection> detections)
    {
        string text = doc.FullText;
        var sorted = detections.OrderBy(d => d.Start).ToList();
        var replaced = new List<(int Start, int End)>();
        var added = new List<ResolvedDetection>();

        foreach (var block in doc.Blocks)
        {
            if (!block.Tabular || block.Units.Count < 2) continue;

            bool headersInFirstRow = HeadersRunAcross(text, block, sorted);
            int headerRow = block.Units.Min(u => u.Row);
            int headerCol = block.Units.Min(u => u.Col);

            // Group the cells into arrays: columns when headers are in the first row, else rows.
            var arrays = block.Units.GroupBy(u => headersInFirstRow ? u.Col : u.Row);
            foreach (var array in arrays)
            {
                var headerCell = array.FirstOrDefault(u => headersInFirstRow ? u.Row == headerRow : u.Col == headerCol);
                var cells = array.Where(u => headersInFirstRow ? u.Row != headerRow : u.Col != headerCol).ToList();
                if (cells.Count == 0) continue;

                string header = headerCell is null ? "" : text[headerCell.Start..headerCell.End].Trim();
                var hits = cells.Select(c => FirstOverlap(sorted, c.Start, c.End)).ToList();
                int withHits = hits.Count(h => h is not null);

                bool sensitiveHeader = header.Length > 0 &&
                                       SensitiveHeaders.Any(k => header.Contains(k, StringComparison.OrdinalIgnoreCase));
                bool mostlyDetected = cells.Count >= 2 && withHits * 2 >= cells.Count;
                if (!sensitiveHeader && !mostlyDetected) continue;

                string type = TypeFromHeader(header) ??
                              hits.Where(h => h is not null).GroupBy(h => h!.EntityType)
                                  .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "VALUE";

                foreach (var cell in cells)
                {
                    if (string.IsNullOrWhiteSpace(text[cell.Start..cell.End])) continue;
                    replaced.Add((cell.Start, cell.End));
                    added.Add(new ResolvedDetection
                    {
                        EntityType = type,
                        Start = cell.Start,
                        End = cell.End,
                        Value = text[cell.Start..cell.End],
                        Confidence = 0.95,
                        OcrConfidence = null,
                        NeedsReview = false,
                    });
                }
            }
        }

        if (added.Count == 0) return detections;

        // Drop the individual detections inside grouped cells; the whole-cell item covers them.
        replaced.Sort((a, b) => a.Start.CompareTo(b.Start));
        var kept = sorted.Where(d => !InsideAny(replaced, d.Start, d.End));
        return kept.Concat(added).OrderBy(d => d.Start).ToList();
    }

    /// <summary>
    /// Headers run across the top when the first row looks like labels (text, no detections) more
    /// than the first column does. Ties go to the first row, the usual layout.
    /// </summary>
    internal static bool HeadersRunAcross(string text, ReviewBlock block, List<ResolvedDetection> sorted)
    {
        int firstRow = block.Units.Min(u => u.Row);
        int firstCol = block.Units.Min(u => u.Col);
        double across = LabelScore(text, block.Units.Where(u => u.Row == firstRow).ToList(), sorted);
        double down = LabelScore(text, block.Units.Where(u => u.Col == firstCol).ToList(), sorted);
        return across >= down;
    }

    private static double LabelScore(string text, List<ReviewUnit> cells, List<ResolvedDetection> sorted)
    {
        if (cells.Count == 0) return 0;
        int labels = 0;
        foreach (var c in cells)
        {
            string value = text[c.Start..c.End].Trim();
            bool looksLikeLabel = value.Length is > 0 and <= 40 && value.Any(char.IsLetter) &&
                                  !value.Any(char.IsDigit) && FirstOverlap(sorted, c.Start, c.End) is null;
            if (looksLikeLabel) labels++;
        }
        return (double)labels / cells.Count;
    }

    private static ResolvedDetection? FirstOverlap(List<ResolvedDetection> sorted, int start, int end)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (sorted[mid].End <= start) lo = mid + 1; else hi = mid; }
        return lo < sorted.Count && sorted[lo].Start < end ? sorted[lo] : null;
    }

    private static bool InsideAny(List<(int Start, int End)> ranges, int start, int end)
    {
        int lo = 0, hi = ranges.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (ranges[mid].End <= start) lo = mid + 1; else hi = mid; }
        return lo < ranges.Count && ranges[lo].Start < end;
    }

    /// <summary>"Date of Birth" → "DATE_OF_BIRTH"; null when the header gives no usable name.</summary>
    private static string? TypeFromHeader(string header)
    {
        string t = Regex.Replace(header.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
        if (t.Length > 24) t = t[..24].Trim('_');
        return t.Length == 0 || char.IsDigit(t[0]) ? null : t;
    }
}
