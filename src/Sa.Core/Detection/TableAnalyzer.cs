using System.Globalization;
using System.Text.RegularExpressions;
using Cloakwing.Document;

namespace Cloakwing.Detection;

public enum ColumnAction { Mask, Keep, FreeText }

/// <summary>What the analyzer decided for the cells of a table; used to judge names found later.</summary>
public sealed class TablePlan
{
    private readonly List<(int Start, int End)> _settled = new List<(int, int)>();
    internal void Settle(int start, int end) => _settled.Add((start, end));
    internal void Seal() => _settled.Sort((a, b) => a.Start.CompareTo(b.Start));

    /// <summary>True when the cell at this position is already decided (masked whole, kept, or a header).</summary>
    public bool IsSettled(int start, int end)
    {
        int lo = 0, hi = _settled.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (_settled[mid].End <= start) lo = mid + 1; else hi = mid; }
        return lo < _settled.Count && _settled[lo].Start < end;
    }
}

/// <summary>How a table reads: the row holding its column headers, or labels down the first column.</summary>
public sealed class TableLayout
{
    /// <summary>False when the block is not really a table (fewer than two rows of two cells).</summary>
    public bool IsTable { get; internal set; }
    /// <summary>Sheet row of the column headers (banner rows above it skipped); 0 when there is none.</summary>
    public int HeaderRow { get; internal set; }
    /// <summary>A two-column label | value sheet: each row's label is its first cell.</summary>
    public bool LabelValue { get; internal set; }
}

/// <summary>
/// Table-aware masking for spreadsheets, CSV/TSV files and pasted delimited text.
///
/// A table is read the way a person reads it: find the header row (skipping banner lines above
/// it), then decide per column. A column whose header names an identifier ("Last Name", "SSN",
/// "Phone") is masked cell by cell and named after the header. A column whose header names
/// clinical or structural content ("Sex", "Result", "Treatment Arm") is left alone. A column with
/// an unknown header is judged by its cells. Two-column label/value sheets are read row by row.
/// Detections never cross a cell boundary.
/// </summary>
public static class TableAnalyzer
{
    public static IReadOnlyList<ResolvedDetection> Apply(string text, IReadOnlyList<ReviewBlock> blocks,
                                                         IReadOnlyList<ResolvedDetection> detections, out TablePlan plan)
    {
        plan = new TablePlan();
        var output = new List<ResolvedDetection>(detections.Count);
        var sorted = detections.OrderBy(d => d.Start).ThenBy(d => d.End).ToList();

        // Detections outside every tabular block pass through untouched.
        var tabular = blocks.Where(b => b.Tabular && b.Units.Count > 0).ToList();
        var tableRanges = tabular.Select(b => (Start: b.Units.Min(u => u.Start), End: b.Units.Max(u => u.End)))
                                 .OrderBy(r => r.Start).ToList();
        foreach (var d in sorted)
            if (!tableRanges.Any(r => d.Start < r.End && r.Start < d.End)) output.Add(d);

        foreach (var block in tabular)
            AnalyzeBlock(text, block, sorted, output, plan);

        plan.Seal();
        return output.OrderBy(d => d.Start).ThenBy(d => d.End).ToList();
    }

    private sealed class Cell
    {
        public ReviewUnit Unit = null!;
        public string Text = "";
        public List<ResolvedDetection> Hits = new List<ResolvedDetection>();
    }

    /// <summary>
    /// The layout of one table (sheet), read the same way masking reads it: the header row is the
    /// first full-width row of labels, so a title or banner row above the table is not taken for it.
    /// </summary>
    public static TableLayout Layout(string text, ReviewBlock block, IReadOnlyList<ResolvedDetection> detections)
    {
        var shape = Read(text, block, detections.OrderBy(d => d.Start).ThenBy(d => d.End).ToList());
        return new TableLayout
        {
            IsTable = shape.IsTable,
            LabelValue = shape.LabelValue,
            HeaderRow = shape.HeaderIndex >= 0 ? shape.Rows[shape.HeaderIndex][0].Unit.Row : 0,
        };
    }

    private sealed class Shape
    {
        public List<Cell> Cells = new List<Cell>();
        public List<List<Cell>> Rows = new List<List<Cell>>();
        public bool IsTable, LabelValue;
        public int HeaderIndex = -1;
    }

    private static void AnalyzeBlock(string text, ReviewBlock block, List<ResolvedDetection> sorted,
                                     List<ResolvedDetection> output, TablePlan plan)
    {
        var shape = Read(text, block, sorted);
        if (!shape.IsTable)
        {
            foreach (var c in shape.Cells) output.AddRange(c.Hits);   // not really a table
            return;
        }
        if (shape.LabelValue)
        {
            LabelValue(text, shape.Rows, output, plan);
            return;
        }
        var rows = shape.Rows;
        int headerIndex = shape.HeaderIndex;

        // Rows above the header (banner, title): ordinary text.
        for (int i = 0; i < Math.Max(headerIndex, 0); i++)
            foreach (var c in rows[i]) output.AddRange(c.Hits);

        var headers = new Dictionary<int, string>();
        if (headerIndex >= 0)
            foreach (var c in rows[headerIndex])
            {
                headers[c.Unit.Col] = c.Text.Trim();
                plan.Settle(c.Unit.Start, c.Unit.End);            // a header is a label, never masked
            }

        var data = rows.Skip(headerIndex + 1).SelectMany(r => r).Where(c => c.Text.Trim().Length > 0);
        foreach (var column in data.GroupBy(c => c.Unit.Col))
        {
            headers.TryGetValue(column.Key, out string? header);
            DecideColumn(text, header ?? "", column.ToList(), output, plan);
        }
    }

    /// <summary>The cells of a block (detections cut to fit inside them), its rows, and its layout.</summary>
    private static Shape Read(string text, ReviewBlock block, List<ResolvedDetection> sorted)
    {
        var shape = new Shape();
        // ---- cells, with the detections cut to fit inside them -----------------------------------
        var units = block.Units.OrderBy(u => u.Start).ToList();
        var cells = new List<Cell>(units.Count);
        int di = 0;
        foreach (var u in units)
        {
            var cell = new Cell { Unit = u, Text = text.Substring(u.Start, u.End - u.Start) };
            while (di < sorted.Count && sorted[di].End <= u.Start) di++;
            for (int k = di; k < sorted.Count && sorted[k].Start < u.End; k++)
            {
                var d = sorted[k];
                if (d.End <= u.Start) continue;
                if (d.Start >= u.Start && d.End <= u.End) { cell.Hits.Add(d); continue; }
                // Crosses a cell boundary. A pattern match over two cells is not a real match;
                // a model name over two cells is split so each cell keeps its part.
                if (!DetectionCleaner.IsModelOnly(d)) continue;
                int s = Math.Max(d.Start, u.Start), e = Math.Min(d.End, u.End);
                while (s < e && !char.IsLetterOrDigit(text[s])) s++;
                while (e > s && !char.IsLetterOrDigit(text[e - 1])) e--;
                if (e - s >= 2) cell.Hits.Add(DetectionCleaner.Copy(d, s, e, text));
            }
            cells.Add(cell);
        }
        shape.Cells = cells;

        var rows = cells.GroupBy(c => c.Unit.Row).OrderBy(g => g.Key)
                        .Select(g => g.OrderBy(c => c.Unit.Col).ToList()).ToList();
        shape.Rows = rows;
        var filled = rows.Select(r => r.Count(c => c.Text.Trim().Length > 0)).ToList();
        var multi = filled.Where(n => n >= 2).OrderBy(n => n).ToList();
        if (multi.Count < 2) return shape;   // not really a table
        shape.IsTable = true;
        int typical = multi[multi.Count / 2];

        if (typical == 2 && LooksLikeLabelValue(rows))
        {
            shape.LabelValue = true;
            return shape;
        }

        // ---- header row: first full-width row of labels ------------------------------------------
        for (int i = 0; i < rows.Count && i < 15; i++)
        {
            if (filled[i] < Math.Max(2, (int)Math.Ceiling(typical * 0.6))) continue;
            int labels = rows[i].Count(c => IsLabel(c));
            if (labels * 10 >= filled[i] * 7 && i + 1 < rows.Count) shape.HeaderIndex = i;
            break;   // the first full-width row is either the header or the table has none
        }
        return shape;
    }

    // =============================================================================================
    // Columns
    // =============================================================================================

    private static void DecideColumn(string text, string header, List<Cell> cells,
                                     List<ResolvedDetection> output, TablePlan plan)
    {
        var (action, _) = HeaderLexicon.Classify(header);
        int n = cells.Count;
        string? type = TypeFromHeader(header);

        if (action == ColumnAction.FreeText)
        {
            int ruleCells = 0, personCells = 0, numeric = 0, zipShaped = 0;
            var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int longCells = 0;
            foreach (var c in cells)
            {
                string t = c.Text.Trim();
                distinct.Add(t);
                if (t.Length > 30 || t.Count(ch => ch == ' ') >= 4) longCells++;   // a sentence, not a code
                if (IsNumber(t)) numeric++;
                if (t.Length == 5 && t.All(char.IsDigit)) zipShaped++;
                int len = Math.Max(1, t.Length);
                if (c.Hits.Any(h => !DetectionCleaner.IsModelOnly(h) && !DetectionCleaner.WeakTypes.Contains(h.EntityType) &&
                                    !h.NeedsReview && (h.End - h.Start) * 2 >= len)) ruleCells++;
                if (c.Hits.Any(h => h.EntityType == "PERSON" && (h.End - h.Start) * 2 >= len)) personCells++;
            }

            bool allNumeric = numeric * 10 >= n * 9;
            bool categorical = n >= 8 && distinct.Count <= Math.Max(6, n / 8) && longCells == 0;

            if (n >= 2 && ruleCells * 2 >= n)
            {
                action = ColumnAction.Mask;                       // e.g. an unlabelled column of e-mails
                type ??= Dominant(cells, modelToo: false);
            }
            else if (allNumeric)
            {
                // Plain numbers: broad patterns (ZIP, card) are noise unless the column is ZIP-shaped.
                bool zips = zipShaped * 10 >= n * 8;
                foreach (var c in cells)
                    output.AddRange(c.Hits.Where(h => !DetectionCleaner.IsModelOnly(h) &&
                                                      (zips || !DetectionCleaner.WeakTypes.Contains(h.EntityType))));
                foreach (var c in cells) plan.Settle(c.Unit.Start, c.Unit.End);
                return;
            }
            else if (categorical && personCells * 2 < n)
            {
                // A handful of repeating codes: model guesses and broad patterns are noise here,
                // but dictionary and pattern hits (a drug name, an e-mail) still count.
                foreach (var c in cells)
                {
                    output.AddRange(c.Hits.Where(h => !DetectionCleaner.IsModelOnly(h) &&
                                                      !DetectionCleaner.WeakTypes.Contains(h.EntityType)));
                    plan.Settle(c.Unit.Start, c.Unit.End);
                }
                return;
            }
            else if (n >= 2 && personCells * 5 >= n * 2)
            {
                action = ColumnAction.Mask;                       // a column of names without a known header
                type ??= "PERSON";
            }
        }

        switch (action)
        {
            case ColumnAction.Mask:
                foreach (var c in cells)
                {
                    var (s, e) = TrimRange(text, c.Unit.Start, c.Unit.End);
                    if (e <= s) continue;
                    output.Add(new ResolvedDetection
                    {
                        EntityType = type ?? "VALUE", Start = s, End = e, Value = text.Substring(s, e - s),
                        Confidence = 0.95, OcrConfidence = null, NeedsReview = false,
                        Evidence = c.Hits.SelectMany(h => h.Evidence).ToList(),
                    });
                    plan.Settle(c.Unit.Start, c.Unit.End);
                }
                break;

            case ColumnAction.Keep:
                // Only unmistakable identifiers survive in a column that is clinical content.
                foreach (var c in cells)
                {
                    output.AddRange(c.Hits.Where(h => StrongTypes.Contains(h.EntityType) && !DetectionCleaner.IsModelOnly(h)));
                    plan.Settle(c.Unit.Start, c.Unit.End);
                }
                break;

            default:
                foreach (var c in cells) output.AddRange(c.Hits);   // free text: keep what was found
                break;
        }
    }

    private static readonly HashSet<string> StrongTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "SSN", "EMAIL", "PHONE", "MRN",
    };

    private static string? Dominant(List<Cell> cells, bool modelToo) =>
        cells.SelectMany(c => c.Hits)
             .Where(h => modelToo || !DetectionCleaner.IsModelOnly(h))
             .GroupBy(h => h.EntityType).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
             .Select(g => g.Key).FirstOrDefault();

    // =============================================================================================
    // Label / value sheets ("Sender Contact | Priscilla ...")
    // =============================================================================================

    private static bool LooksLikeLabelValue(List<List<Cell>> rows)
    {
        var pairs = rows.Where(r => r.Count(c => c.Text.Trim().Length > 0) == 2).ToList();
        if (pairs.Count < 3) return false;
        // A real two-column table announces itself with two known headers.
        var first = pairs[0];
        if (first.All(c => HeaderLexicon.Classify(c.Text).Action != ColumnAction.FreeText)) return false;

        int labels = 0, detected = 0;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in pairs)
        {
            var key = r.OrderBy(c => c.Unit.Col).First();
            if (IsLabel(key) && !key.Text.Any(char.IsDigit)) labels++;
            if (key.Hits.Any(h => !h.NeedsReview)) detected++;
            keys.Add(key.Text.Trim());
        }
        return labels * 10 >= pairs.Count * 9 && detected * 5 < pairs.Count && keys.Count * 10 >= pairs.Count * 9;
    }

    private static void LabelValue(string text, List<List<Cell>> rows, List<ResolvedDetection> output, TablePlan plan)
    {
        foreach (var row in rows)
        {
            var filled = row.Where(c => c.Text.Trim().Length > 0).OrderBy(c => c.Unit.Col).ToList();
            if (filled.Count != 2)
            {
                foreach (var c in filled) output.AddRange(c.Hits);
                continue;
            }
            Cell key = filled[0], value = filled[1];
            plan.Settle(key.Unit.Start, key.Unit.End);
            output.AddRange(key.Hits.Where(h => !DetectionCleaner.IsModelOnly(h) && StrongTypes.Contains(h.EntityType)));

            var (action, _) = HeaderLexicon.Classify(key.Text);
            if (action == ColumnAction.Mask)
            {
                var (s, e) = TrimRange(text, value.Unit.Start, value.Unit.End);
                if (e > s)
                    output.Add(new ResolvedDetection
                    {
                        EntityType = TypeFromHeader(key.Text) ?? "VALUE", Start = s, End = e,
                        Value = text.Substring(s, e - s), Confidence = 0.95, OcrConfidence = null, NeedsReview = false,
                    });
                plan.Settle(value.Unit.Start, value.Unit.End);
            }
            else if (action == ColumnAction.Keep)
            {
                output.AddRange(value.Hits.Where(h => StrongTypes.Contains(h.EntityType) && !DetectionCleaner.IsModelOnly(h)));
                plan.Settle(value.Unit.Start, value.Unit.End);
            }
            else
            {
                output.AddRange(value.Hits);
            }
        }
    }

    // =============================================================================================
    // Helpers
    // =============================================================================================

    /// <summary>A header-like cell: short, has letters, is not a number, holds no pattern match.</summary>
    private static bool IsLabel(Cell c)
    {
        string t = c.Text.Trim();
        if (t.Length == 0 || t.Length > 60 || !t.Any(char.IsLetter) || IsNumber(t)) return false;
        return !c.Hits.Any(h => !DetectionCleaner.IsModelOnly(h) && !h.NeedsReview);
    }

    private static bool IsNumber(string t) =>
        double.TryParse(t, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _);

    private static (int Start, int End) TrimRange(string text, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return (start, end);
    }

    /// <summary>"Date of Birth" → "DATE_OF_BIRTH"; null when the header gives no usable name.</summary>
    public static string? TypeFromHeader(string header)
    {
        string t = Regex.Replace(header.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
        if (t.Length > 24) t = t.Substring(0, 24).Trim('_');
        return t.Length == 0 || char.IsDigit(t[0]) ? null : t;
    }
}

/// <summary>Reads a column header (or a label) and says what kind of content sits under it.</summary>
public static class HeaderLexicon
{
    // Headers that name clinical / structural content. Checked first, so "Subject Status" is kept
    // even though "subject" alone would mark an identifier.
    private static readonly HashSet<string> KeepAny = new HashSet<string>(StringComparer.Ordinal)
    {
        "sex", "gender", "race", "ethnicity", "ecog", "weight", "height", "bmi", "serious", "ongoing", "severity",
        "grade", "flag", "result", "results", "outcome", "frequency", "indication", "route", "visit", "cycle",
        "relationship", "causality", "units", "unit", "dose", "dosage", "strength", "status", "stage", "arm",
        "cohort", "quantity", "qty", "count", "score", "percent", "percentage", "version", "phase",
    };
    private static readonly HashSet<string> KeepTail = new HashSet<string>(StringComparer.Ordinal)
    {
        "type", "category", "class", "group", "term", "test", "low", "high", "min", "max", "mean", "median",
        "range", "site", "description", "method", "format", "level", "code", "taken", "reason", "value",
    };
    private static readonly HashSet<string> KeepHead = new HashSet<string>(StringComparer.Ordinal) { "action", "ref", "reference" };

    private static readonly HashSet<string> MaskAny = new HashSet<string>(StringComparer.Ordinal)
    {
        "surname", "forename", "dob", "birth", "birthdate", "birthday", "ssn", "social", "mrn", "phone", "telephone",
        "tel", "mobile", "cell", "fax", "email", "mail", "address", "street", "city", "town", "county", "zip",
        "zipcode", "postal", "postcode", "passport", "license", "licence", "policy", "insurance", "insurer",
        "account", "iban", "physician", "doctor", "investigator", "analyst", "operator", "technician", "nurse",
        "contact", "guardian", "kin", "emergency", "signature", "username", "login", "initials", "patient",
        "participant", "subject", "member", "employee", "lot", "batch", "institution", "employer", "hospital",
        "clinic", "author", "reviewer", "approver", "owner", "recipient", "sender", "url", "ip",
    };
    // "name" marks an identifier unless it names a thing rather than a person.
    private static readonly HashSet<string> NotPersonName = new HashSet<string>(StringComparer.Ordinal)
    {
        "test", "drug", "product", "medication", "file", "sheet", "study", "protocol", "trade", "brand", "generic",
        "parameter", "column", "field", "visit", "arm", "group", "class", "term", "analyte", "assay", "method",
        "instrument", "dataset", "table", "variable", "compound", "project", "document", "event",
    };

    public static (ColumnAction Action, string? Reason) Classify(string header)
    {
        var tokens = Regex.Split(header.ToLowerInvariant(), @"[^a-z0-9]+").Where(t => t.Length > 0).ToArray();
        if (tokens.Length == 0 || tokens.Length > 6) return (ColumnAction.FreeText, null);
        string last = tokens[tokens.Length - 1];

        // "Emergency Contact", "Patient Name": identifiers win when the head noun says so.
        bool name = tokens.Contains("name") && !tokens.Any(t => NotPersonName.Contains(t));
        if (name) return (ColumnAction.Mask, "name");
        if (tokens.Length == 1 && (last == "mi" || last == "id")) return (ColumnAction.Mask, last);
        // Date columns are judged by their cells ("Dose Date" must not be kept because of "dose").
        if ((last == "date" || last == "datetime" || last == "time") && !tokens.Contains("birth"))
            return (ColumnAction.FreeText, null);

        if (tokens.Any(t => KeepAny.Contains(t)) || KeepTail.Contains(last) || KeepHead.Contains(tokens[0]))
            return (ColumnAction.Keep, null);

        foreach (string t in tokens)
            if (MaskAny.Contains(t)) return (ColumnAction.Mask, t);
        if (header.IndexOf("middle initial", StringComparison.OrdinalIgnoreCase) >= 0) return (ColumnAction.Mask, "mi");
        if (header.IndexOf("next of kin", StringComparison.OrdinalIgnoreCase) >= 0) return (ColumnAction.Mask, "kin");
        return (ColumnAction.FreeText, null);
    }
}
