using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cloakwing.App.Review;

public enum RuleAction { Mask, Keep }

public enum RuleKind { Keyword, Column, Row, Type }

/// <summary>A user rule: mask or keep a keyword, column, row(s), or a whole detected type.</summary>
public sealed class Rule
{
    public RuleAction Action { get; set; }
    public RuleKind Kind { get; init; }
    public string Value { get; init; } = "";
    public string Label { get; init; } = "";
}

/// <summary>A cell (table) or line (text) of the document. Offsets are into the full text.</summary>
public sealed record Unit(int Row, int Col, int Start, int End);

public sealed record Block(string Name, bool Tabular, IReadOnlyList<Unit> Units);

/// <summary>A detection reported by the engine, with its default decision.</summary>
public sealed record Detection(int Start, int End, string Type, bool NeedsReview, bool Mask, string Source);

/// <summary>One highlight in the review: a span of text and whether it will be masked.</summary>
public sealed class Span
{
    public int Start { get; init; }
    public int End { get; init; }
    public string Type { get; init; } = "";
    public bool Mask { get; set; }
    public bool Review { get; init; }
    public string Reason { get; set; } = "";
    public string Id => $"{Start}:{End}";
}

public sealed record TypeSummary(string Type, int Count, bool Review, bool Kept);

/// <summary>
/// The document under review plus the user's decisions. Decisions are evaluated locally, so every
/// click updates the preview instantly; the engine is only called to open and to save.
/// Precedence: a single clicked highlight &gt; keep rules &gt; mask rules &gt; automatic detection.
/// </summary>
public sealed class ReviewModel
{
    public string Name { get; }
    public string Extension { get; }
    public string? Path { get; }
    public string FullText { get; }
    public IReadOnlyList<Block> Blocks { get; }
    public IReadOnlyList<Detection> Detections { get; private set; }

    public List<Rule> Rules { get; } = new();
    public Dictionary<string, bool> Overrides { get; } = new();
    public bool FirstRowIsHeader { get; set; } = true;

    /// <summary>Evaluated highlights, in document order, never overlapping.</summary>
    public IReadOnlyList<Span> Spans { get; private set; } = Array.Empty<Span>();

    public bool IsTabular => Blocks.Any(b => b.Tabular);

    public ReviewModel(JsonObject opened)
    {
        Name = (string?)opened["name"] ?? "Document";
        Extension = (string?)opened["ext"] ?? ".txt";
        Path = (string?)opened["path"];
        FullText = (string?)opened["full_text"] ?? "";

        var blocks = new List<Block>();
        foreach (var b in opened["blocks"] as JsonArray ?? new JsonArray())
        {
            if (b is not JsonObject bo) continue;
            var units = new List<Unit>();
            foreach (var u in bo["units"] as JsonArray ?? new JsonArray())
                if (u is JsonArray a && a.Count == 4)
                    units.Add(new Unit(a[0]!.GetValue<int>(), a[1]!.GetValue<int>(), a[2]!.GetValue<int>(), a[3]!.GetValue<int>()));
            blocks.Add(new Block((string?)bo["name"] ?? "Document", bo["tabular"]?.GetValue<bool>() == true, units));
        }
        Blocks = blocks;

        var dets = new List<Detection>();
        foreach (var d in opened["detections"] as JsonArray ?? new JsonArray())
            if (d is JsonObject o)
                dets.Add(new Detection(o["start"]!.GetValue<int>(), o["end"]!.GetValue<int>(), (string?)o["type"] ?? "VALUE",
                                       o["needs_review"]?.GetValue<bool>() == true, o["mask"]?.GetValue<bool>() == true,
                                       (string?)o["source"] ?? "rules"));
        Detections = dets;
        Evaluate();
    }

    /// <summary>
    /// Add names found later by the background check. A name that overlaps something already
    /// detected is dropped: what the user has been looking at does not change under them.
    /// </summary>
    public int AddDetections(JsonArray? found)
    {
        var merged = Detections.OrderBy(d => d.Start).ToList();
        int added = 0;
        foreach (var d in found ?? new JsonArray())
        {
            if (d is not JsonObject o) continue;
            int start = o["start"]!.GetValue<int>(), end = o["end"]!.GetValue<int>();
            if (end <= start || end > FullText.Length) continue;
            int lo = 0, hi = merged.Count;
            while (lo < hi) { int mid = (lo + hi) / 2; if (merged[mid].End <= start) lo = mid + 1; else hi = mid; }
            if (lo < merged.Count && merged[lo].Start < end) continue;
            merged.Insert(lo, new Detection(start, end, (string?)o["type"] ?? "PERSON", o["needs_review"]?.GetValue<bool>() == true,
                                            o["mask"]?.GetValue<bool>() == true, "bertner"));
            added++;
        }
        if (added > 0) { Detections = merged; Evaluate(); }
        return added;
    }

    // ----- rules ---------------------------------------------------------------------------------

    public Rule? RuleFor(RuleKind kind, string value) =>
        Rules.FirstOrDefault(r => r.Kind == kind && string.Equals(r.Value, value, StringComparison.OrdinalIgnoreCase));

    public void AddRule(RuleAction action, RuleKind kind, string value, string? label = null)
    {
        value = value.Trim();
        if (value.Length == 0) return;
        Rules.RemoveAll(r => r.Kind == kind && string.Equals(r.Value, value, StringComparison.OrdinalIgnoreCase));
        Rules.Add(new Rule { Action = action, Kind = kind, Value = value, Label = label ?? value });
        Evaluate();
    }

    /// <summary>Heading click: automatic → mask all → keep all → automatic.</summary>
    public void Cycle(RuleKind kind, string value, string label)
    {
        var r = RuleFor(kind, value);
        if (r is null) { AddRule(RuleAction.Mask, kind, value, label); return; }
        if (r.Action == RuleAction.Mask) r.Action = RuleAction.Keep;
        else Rules.Remove(r);
        Evaluate();
    }

    public void RemoveRule(Rule rule)
    {
        Rules.Remove(rule);
        Evaluate();
    }

    /// <summary>Flip one highlight. This wins over every rule.</summary>
    public void Toggle(Span span)
    {
        Overrides[span.Id] = !span.Mask;
        Evaluate();
    }

    public string HeaderOf(Block block, int col)
    {
        if (!FirstRowIsHeader || !block.Tabular || block.Units.Count == 0) return "";
        int headerRow = block.Units.Min(u => u.Row);
        var cell = block.Units.FirstOrDefault(u => u.Row == headerRow && u.Col == col);
        return cell is null ? "" : FullText[cell.Start..cell.End].Trim();
    }

    public static string ColumnLetter(int col)
    {
        string s = "";
        for (; col > 0; col = (col - 1) / 26) s = (char)('A' + (col - 1) % 26) + s;
        return s;
    }

    // ----- evaluation ----------------------------------------------------------------------------

    public void Evaluate()
    {
        var spans = Detections
            .Where(d => d.End > d.Start && d.End <= FullText.Length)
            .Select(d => new Span { Start = d.Start, End = d.End, Type = d.Type, Mask = d.Mask, Review = d.NeedsReview,
                                    Reason = d.NeedsReview ? "detected, needs review" : "detected automatically" })
            .OrderBy(s => s.Start).ToList();
        RemoveOverlaps(spans);

        var maskKeywords = Rules.Where(r => r.Kind == RuleKind.Keyword && r.Action == RuleAction.Mask).ToList();
        var keepKeywords = Rules.Where(r => r.Kind == RuleKind.Keyword && r.Action == RuleAction.Keep).ToList();
        var keepTypes = Rules.Where(r => r.Kind == RuleKind.Type && r.Action == RuleAction.Keep)
                             .Select(r => r.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Mask rules: keywords first, then whole cells/lines (which absorb anything inside them).
        foreach (var block in Blocks)
            foreach (var unit in block.Units)
                foreach (var rule in maskKeywords)
                    foreach (var (s, e) in Occurrences(rule.Value, unit))
                        Force(spans, s, e, "KEYWORD", "keyword rule", unit);

        foreach (var block in Blocks)
        {
            int headerRow = block.Tabular && FirstRowIsHeader && block.Units.Count > 0 ? block.Units.Min(u => u.Row) : -1;
            foreach (var unit in block.Units)
            {
                bool byRow = MatchRow(block, unit.Row, RuleAction.Mask);
                bool byCol = block.Tabular && unit.Row != headerRow && MatchColumn(block, unit.Col, RuleAction.Mask);
                if (!byRow && !byCol) continue;
                string type = byCol ? TypeFromHeader(HeaderOf(block, unit.Col)) : block.Tabular ? "ROW" : "LINE";
                Force(spans, unit.Start, unit.End, type, byCol ? "column rule" : "row rule", unit, absorb: true);
            }
        }

        // Keep rules beat mask rules.
        foreach (var s in spans)
            if (keepTypes.Contains(s.Type)) { s.Mask = false; s.Reason = "type kept"; }

        foreach (var block in Blocks)
            foreach (var unit in block.Units)
            {
                bool keepUnit = MatchRow(block, unit.Row, RuleAction.Keep) ||
                                (block.Tabular && MatchColumn(block, unit.Col, RuleAction.Keep));
                var inside = spans.Where(s => s.Start < unit.End && s.End > unit.Start);
                if (keepUnit)
                {
                    foreach (var s in inside) { s.Mask = false; s.Reason = "kept by column/row rule"; }
                    continue;
                }
                foreach (var rule in keepKeywords)
                    foreach (var (ks, ke) in Occurrences(rule.Value, unit))
                        foreach (var s in spans.Where(s => s.Start < ke && s.End > ks))
                        { s.Mask = false; s.Reason = "kept by keyword rule"; }
            }

        // A single clicked highlight beats everything.
        foreach (var s in spans)
            if (Overrides.TryGetValue(s.Id, out bool mask)) { s.Mask = mask; s.Reason = "your choice"; }

        Spans = spans.OrderBy(s => s.Start).ToList();
    }

    private static void RemoveOverlaps(List<Span> sorted)
    {
        for (int i = sorted.Count - 1; i > 0; i--)
            if (sorted[i].Start < sorted[i - 1].End) sorted.RemoveAt(i);
    }

    /// <summary>
    /// Add a rule-driven span. A keyword span grows to swallow detections it touches; a whole-unit
    /// span (<paramref name="absorb"/>) simply replaces everything inside the cell or line.
    /// </summary>
    private void Force(List<Span> spans, int start, int end, string type, string reason, Unit unit, bool absorb = false)
    {
        foreach (var s in spans.Where(s => s.Start < end && s.End > start).ToList())
        {
            if (!absorb)
            {
                start = Math.Max(unit.Start, Math.Min(start, s.Start));
                end = Math.Min(unit.End, Math.Max(end, s.End));
            }
            spans.Remove(s);
        }
        if (string.IsNullOrWhiteSpace(FullText[start..end])) return;
        spans.Add(new Span { Start = start, End = end, Type = type, Mask = true, Review = false, Reason = reason });
    }

    /// <summary>Case-insensitive occurrences of a keyword (or "re:" pattern) inside one unit.</summary>
    private IEnumerable<(int Start, int End)> Occurrences(string keyword, Unit unit)
    {
        string text = FullText[unit.Start..unit.End];
        if (keyword.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            MatchCollection matches;
            try
            {
                matches = Regex.Matches(text, keyword[3..], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                                        TimeSpan.FromMilliseconds(250));
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                yield break; // an invalid or runaway pattern matches nothing
            }
            foreach (Match m in matches)
                if (m.Length > 0) yield return (unit.Start + m.Index, unit.Start + m.Index + m.Length);
            yield break;
        }

        for (int i = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(keyword, i + keyword.Length, StringComparison.OrdinalIgnoreCase))
            yield return (unit.Start + i, unit.Start + i + keyword.Length);
    }

    /// <summary>Column rule values: "Sheet!#3" (heading click), "B", "Patient Name", "Sheet1!B".</summary>
    private bool MatchColumn(Block block, int col, RuleAction action)
    {
        foreach (var r in Rules)
        {
            if (r.Kind != RuleKind.Column || r.Action != action) continue;
            if (!SplitScope(r.Value, block, out string spec)) continue;
            if (spec.StartsWith('#') && int.TryParse(spec[1..], out int idx)) { if (idx == col) return true; continue; }
            if (spec.Equals(ColumnLetter(col), StringComparison.OrdinalIgnoreCase)) return true;
            string header = HeaderOf(block, col);
            if (header.Length > 0 && spec.Equals(header, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Row rule values: "5", "10-12", "Sheet1!5".</summary>
    private bool MatchRow(Block block, int row, RuleAction action)
    {
        foreach (var r in Rules)
        {
            if (r.Kind != RuleKind.Row || r.Action != action) continue;
            if (!SplitScope(r.Value, block, out string spec)) continue;
            var parts = spec.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(parts[0], out int from)) continue;
            int to = parts.Length == 2 && int.TryParse(parts[1], out int t) ? t : from;
            if (row >= Math.Min(from, to) && row <= Math.Max(from, to)) return true;
        }
        return false;
    }

    /// <summary>Splits "Scope!spec". False when the rule is scoped to a different sheet/table.</summary>
    private static bool SplitScope(string value, Block block, out string spec)
    {
        int bang = value.LastIndexOf('!');
        spec = bang >= 0 ? value[(bang + 1)..].Trim() : value.Trim();
        return bang < 0 || value[..bang].Trim().Equals(block.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"Conc (ng/mL)" → "CONC_NG_ML", so a masked column yields [CONC_NG_ML_1].</summary>
    private static string TypeFromHeader(string header)
    {
        string t = Regex.Replace(header.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
        if (t.Length > 24) t = t[..24].Trim('_');
        return t.Length == 0 || char.IsDigit(t[0]) ? "VALUE" : t;
    }

    // ----- summaries -----------------------------------------------------------------------------

    public int MaskedCount => Spans.Count(s => s.Mask);
    public int KeptCount => Spans.Count(s => !s.Mask);
    public int ReviewCount => Spans.Count(s => s.Review && !Overrides.ContainsKey(s.Id));

    public IReadOnlyList<TypeSummary> Types() =>
        Spans.GroupBy(s => s.Type, StringComparer.OrdinalIgnoreCase)
             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
             .Select(g => new TypeSummary(g.Key, g.Count(), g.Any(s => s.Review),
                                          RuleFor(RuleKind.Type, g.Key) is not null))
             .ToList();

    /// <summary>The spans to send to the engine when saving.</summary>
    public JsonArray ApprovedSpans()
    {
        var arr = new JsonArray();
        foreach (var s in Spans.Where(s => s.Mask))
            arr.Add(new JsonObject { ["start"] = s.Start, ["end"] = s.End, ["type"] = s.Type });
        return arr;
    }
}
