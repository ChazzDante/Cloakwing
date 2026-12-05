using System.Text;

namespace Cloakwing.Detection;

/// <summary>
/// Finds where a selection made in Word lies in the scanned document text, so the sidebar can mask
/// or unmask exactly what the user highlighted: a few words, whole paragraphs, or table cells.
///
/// Word and the scanner see slightly different text: the scanner also reads field codes and
/// deleted (tracked) text, Word reports table cells and line breaks with its own marks, and
/// spacing differs. Both sides are therefore compared on letters and digits only, a selection is
/// matched piece by piece (one piece per paragraph, line or table cell, in document order), and
/// short runs of scanner-only text inside a piece (a hyperlink's field code, for example) are
/// skipped. When the same text occurs more than once, the text just before and after the
/// selection decides.
/// </summary>
public static class SelectionLocator
{
    private const int MaxInsert = 400;        // scanner-only characters skipped inside one piece
    private const int MaxGap = 3000;          // characters allowed between two consecutive pieces
    private const int FarGap = 200_000;       // a piece not found nearby is looked for this far ahead
    private const int FarMinLength = 8;       // ... if it is long enough to be recognisable
    private const int MaxCandidates = 5_000;
    private const int ContextChars = 200;
    private const int TrialPieces = 8;        // pieces compared when choosing between start positions
    private static readonly int[] Sizes = { 24, 12, 6, 3, 1 };

    private sealed class Normalized
    {
        public string Text = "";
        public int[] Map = Array.Empty<int>();   // index in Text -> index in the original string
    }

    private static readonly object CacheLock = new();
    private static string? _cachedSource;
    private static object? _cachedHidden;
    private static Normalized? _cached;

    /// <summary>
    /// Locate each piece of a selection (in document order) in <paramref name="fullText"/>.
    /// <paramref name="before"/> and <paramref name="after"/> are the text Word shows just before and
    /// after the selection. <paramref name="hidden"/> are parts of the text Word does not show (field
    /// codes, sorted by start); they are skipped. Returns one (start, end) per piece, or null for a
    /// piece that could not be found (or has no letters or digits).
    /// </summary>
    public static List<(int Start, int End)?> Locate(string fullText, IReadOnlyList<string> pieces,
                                                     string? before = null, string? after = null,
                                                     IReadOnlyList<(int Start, int End)>? hidden = null)
    {
        var result = new List<(int Start, int End)?>(pieces.Count);
        for (int i = 0; i < pieces.Count; i++) result.Add(null);
        if (string.IsNullOrEmpty(fullText) || pieces.Count == 0) return result;

        var text = NormalizeCached(fullText, hidden);
        var norm = pieces.Select(p => Normalize(p ?? "").Text).ToList();
        int firstPiece = norm.FindIndex(n => n.Length > 0);
        if (firstPiece < 0) return result;
        int lastPiece = norm.FindLastIndex(n => n.Length > 0);

        string nb = Normalize(before ?? "").Text, na = Normalize(after ?? "").Text;
        if (nb.Length > ContextChars) nb = nb.Substring(nb.Length - ContextChars);
        if (na.Length > ContextChars) na = na.Substring(0, ContextChars);

        // Anchor on the first piece that occurs anywhere (normally the first piece itself).
        int anchor = -1;
        List<int> candidates = new();
        for (int i = firstPiece; i <= lastPiece && i - firstPiece < 5; i++)
        {
            if (norm[i].Length == 0) continue;
            candidates = Candidates(text.Text, norm[i], i == firstPiece ? nb : "");
            if (candidates.Count > 0) { anchor = i; break; }
        }
        if (anchor < 0) return result;

        // Choose the start: the most pieces lined up (checking the first few), then the best
        // agreement with the text around the selection, then the least text skipped.
        int best = -1;
        long bestScore = long.MinValue;
        foreach (int c in candidates)
        {
            var first = MatchFrom(text.Text, norm[anchor], c, 0);
            if (first is null) continue;
            int matched = 1, tried = 1, pos = first.Value.End;
            long skipped = first.Value.Skipped;
            int i = anchor + 1;
            for (; i <= lastPiece && tried < TrialPieces; i++)
            {
                if (norm[i].Length == 0) continue;
                tried++;
                var m = MatchFrom(text.Text, norm[i], pos, MaxGap);
                if (m is null) continue;
                matched++;
                skipped += m.Value.Skipped + (m.Value.Start - pos);
                pos = m.Value.End;
            }
            int context = (anchor == firstPiece ? CommonSuffix(text.Text, first.Value.Start, nb) : 0)
                          + (i > lastPiece ? CommonPrefix(text.Text, pos, na) : 0);
            long score = matched * 1_000_000_000L + context * 10_000L - Math.Min(skipped, 9_999L);
            if (score > bestScore) { bestScore = score; best = c; }
        }
        if (best < 0) return result;

        // Full pass from the chosen start; a piece not found nearby is looked for further ahead.
        var spans = new (int Start, int End)?[pieces.Count];
        var start = MatchFrom(text.Text, norm[anchor], best, 0)!.Value;
        spans[anchor] = (start.Start, start.End);
        int cursor = start.End;
        for (int i = anchor + 1; i <= lastPiece; i++)
        {
            if (norm[i].Length == 0) continue;
            var m = MatchFrom(text.Text, norm[i], cursor, MaxGap)
                    ?? (norm[i].Length >= FarMinLength ? MatchFrom(text.Text, norm[i], cursor, FarGap) : null);
            if (m is null) continue;
            spans[i] = (m.Value.Start, m.Value.End);
            cursor = m.Value.End;
        }

        for (int i = 0; i < spans.Length; i++)
        {
            if (spans[i] is not { } s) continue;
            int os = text.Map[s.Start], oe = text.Map[s.End - 1] + 1;
            result[i] = Widen(fullText, os, oe, pieces[i] ?? "");
        }
        return result;
    }

    /// <summary>Grow a span to whole words, so masking never leaves half a name behind.</summary>
    public static (int Start, int End) ExpandToWords(string text, int start, int end)
    {
        while (start > 0 && char.IsLetterOrDigit(text[start - 1])) start--;
        while (end < text.Length && char.IsLetterOrDigit(text[end])) end++;
        return (start, end);
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Positions where a piece could start: with the text before the selection attached
    /// when that is found (few, exact), otherwise every place the start of the piece occurs.</summary>
    private static List<int> Candidates(string text, string piece, string before)
    {
        var list = new List<int>();
        if (before.Length >= 4)
        {
            string tail = before.Substring(Math.Max(0, before.Length - 24));
            string key = tail + piece.Substring(0, Math.Min(24, piece.Length));
            for (int i = text.IndexOf(key, StringComparison.Ordinal); i >= 0 && list.Count < MaxCandidates;
                 i = text.IndexOf(key, i + 1, StringComparison.Ordinal))
                list.Add(i + tail.Length);
            if (list.Count > 0) return list;
        }
        // Longest start first; a shorter one when text the selection does not show (a field code)
        // interrupts the piece near its start.
        int lastK = -1;
        foreach (int len in new[] { 32, 12, 6, 3, 1 })
        {
            int k = Math.Min(len, piece.Length);
            if (k == lastK) continue;
            lastK = k;
            string head = piece.Substring(0, k);
            for (int i = text.IndexOf(head, StringComparison.Ordinal); i >= 0 && list.Count < MaxCandidates;
                 i = text.IndexOf(head, i + 1, StringComparison.Ordinal))
                list.Add(i);
            if (list.Count > 0) break;
        }
        return list;
    }

    /// <summary>
    /// Match a normalized piece in the normalized text, its first chunk starting within
    /// <paramref name="firstWindow"/> characters of <paramref name="pos"/>. The piece is matched in
    /// chunks, longest first; only a chunk long enough to be telling may jump over text the
    /// selection does not show, so letters are never picked up one by one from unrelated text.
    /// </summary>
    private static (int Start, int End, int Skipped)? MatchFrom(string text, string piece, int pos, int firstWindow)
    {
        int i = 0, start = -1, skipped = 0;
        while (i < piece.Length)
        {
            int remaining = piece.Length - i;
            bool ok = false;
            foreach (int size in Sizes)
            {
                int k = Math.Min(size, remaining);
                bool first = start < 0;
                bool mayJump = k >= 6 || (k == remaining && (first || k >= 3));
                int window = !mayJump ? 0 : first ? firstWindow : Math.Max(0, MaxInsert - skipped);
                int j = IndexWithin(text, piece, i, k, pos, window);
                if (j < 0) continue;
                if (first) start = j; else skipped += j - pos;
                pos = j + k;
                i += k;
                ok = true;
                break;
            }
            if (!ok)
            {
                // A character or two at the very end that the scanned text lacks: keep what matched.
                if (start >= 0 && remaining <= 2 && i >= 4) return (start, pos, skipped + remaining);
                return null;
            }
        }
        return (start, pos, skipped);
    }

    /// <summary>First j in [from, from + window] where piece[ps..ps+k] occurs in text, or -1.</summary>
    private static int IndexWithin(string text, string piece, int ps, int k, int from, int window)
    {
        if (from < 0 || from + k > text.Length) return -1;
        int count = Math.Min(window + k, text.Length - from);
        return text.IndexOf(piece.Substring(ps, k), from, count, StringComparison.Ordinal);
    }

    private static int CommonSuffix(string text, int end, string before)
    {
        int k = 0;
        while (k < before.Length && end - 1 - k >= 0 && text[end - 1 - k] == before[before.Length - 1 - k]) k++;
        return k;
    }

    private static int CommonPrefix(string text, int start, string after)
    {
        int k = 0;
        while (k < after.Length && start + k < text.Length && text[start + k] == after[k]) k++;
        return k;
    }

    /// <summary>Take in punctuation the selection itself started or ended with: "(813) 555-0142".</summary>
    private static (int Start, int End) Widen(string text, int start, int end, string piece)
    {
        string raw = piece.Trim();
        int lead = 0;
        while (lead < raw.Length && !char.IsLetterOrDigit(raw[lead]) && !char.IsWhiteSpace(raw[lead])) lead++;
        for (int i = lead - 1; i >= 0 && start > 0 && text[start - 1] == raw[i]; i--) start--;
        int trail = 0;
        while (trail < raw.Length && !char.IsLetterOrDigit(raw[raw.Length - 1 - trail]) && !char.IsWhiteSpace(raw[raw.Length - 1 - trail])) trail++;
        for (int i = raw.Length - trail; i < raw.Length && end < text.Length && text[end] == raw[i]; i++) end++;
        return (start, end);
    }

    private static Normalized NormalizeCached(string source, IReadOnlyList<(int Start, int End)>? hidden)
    {
        lock (CacheLock)
        {
            if (!ReferenceEquals(source, _cachedSource) || !ReferenceEquals(hidden, _cachedHidden) || _cached is null)
            {
                _cached = Normalize(source, hidden);
                _cachedSource = source;
                _cachedHidden = hidden;
            }
            return _cached;
        }
    }

    /// <summary>Letters and digits only, lower case, with a map back to the original positions.
    /// Characters inside <paramref name="hidden"/> ranges are left out.</summary>
    private static Normalized Normalize(string s, IReadOnlyList<(int Start, int End)>? hidden = null)
    {
        var sb = new StringBuilder(s.Length);
        var map = new List<int>(s.Length);
        int h = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (hidden is not null)
            {
                while (h < hidden.Count && hidden[h].End <= i) h++;
                if (h < hidden.Count && hidden[h].Start <= i) { i = hidden[h].End - 1; continue; }
            }
            char c = s[i];
            if (!char.IsLetterOrDigit(c)) continue;
            sb.Append(char.ToLowerInvariant(c));
            map.Add(i);
        }
        return new Normalized { Text = sb.ToString(), Map = map.ToArray() };
    }
}
