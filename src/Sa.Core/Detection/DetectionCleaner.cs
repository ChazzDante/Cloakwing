using System.Text.RegularExpressions;

namespace Cloakwing.Detection;

/// <summary>
/// Post-processing that applies to every kind of text, before grouping:
///  1. Clean language-model hits: cut them at line breaks, drop the ones that are only generic
///     vocabulary (labels such as "PI Phone / Email", terms such as "Kaplan-Meier"), single
///     letters, and hits inside ALL-CAPS banner lines where a cased model is unreliable.
///  2. "Found once, mask everywhere": a value that is masked in one place is masked wherever else
///     it appears, and a person's surname is masked wherever it stands alone ("J. Whitcombe").
/// Rule and dictionary hits are never dropped here; the validated core takes precedence.
/// </summary>
public static class DetectionCleaner
{
    /// <summary>Types whose patterns are broad enough to hit ordinary numbers.</summary>
    public static readonly HashSet<string> WeakTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ZIP", "CREDIT_CARD", "NPI", "DEA",
    };

    // Words that never identify anyone on their own. A model hit made only of these is dropped.
    private static readonly HashSet<string> Generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // document / form labels
        "pi", "principal", "coordinating", "investigator", "investigators", "sponsor", "sponsors", "study", "trial",
        "protocol", "statistician", "statistical", "statistics", "biostatistics", "biostatistical", "medical",
        "monitor", "monitoring", "contact", "contacts", "phone", "email", "fax", "address", "institution",
        "site", "sites", "role", "name", "signature", "date", "version", "title", "number", "id", "head", "of",
        "and", "the", "for", "to", "in", "on", "by", "or", "a", "an", "per", "set", "sets", "plan", "analysis",
        "analyses", "data", "committee", "safety", "full", "page", "document", "history", "draft", "appendix",
        "table", "figure", "listing", "summary", "changes", "license", "method", "transfer", "manifest",
        "sender", "receiver", "sending", "receiving", "party", "format", "file", "type", "classification",
        "confidential", "mock", "synthetic", "testing", "only", "sample", "records", "record", "dataset",
        // clinical vocabulary
        "patient", "patients", "subject", "subjects", "participant", "participants", "treatment", "arm",
        "dose", "dosing", "visit", "screening", "baseline", "phase", "randomized", "randomization", "blind",
        "double", "placebo", "controlled", "multicenter", "efficacy", "pharmacokinetics", "pharmacokinetic",
        "adverse", "event", "events", "serious", "grade", "outcome", "result", "results", "test", "lab", "labs",
        "laboratory", "disease", "stage", "status", "ongoing", "completed", "discontinued", "withdrew", "consent",
        "informed", "demographics", "concomitant", "medication", "medications", "meds", "indication", "frequency",
        "route", "unit", "units", "flag", "low", "high", "ref", "reference", "weight", "height", "sex", "male",
        "female", "race", "ethnicity", "white", "black", "asian", "african", "american", "hispanic", "latino",
        "latina", "other", "not", "reported", "unknown", "yes", "no", "none", "total", "term", "preferred",
        "system", "organ", "class", "disorders", "general", "related", "possibly", "recovered", "resolved",
        "interim", "final", "primary", "secondary", "endpoint", "endpoints", "objective", "objectives",
        "response", "survival", "progression", "free", "overall", "hazard", "ratio", "confidence", "interval",
        "hemoglobin", "creatinine", "calcium", "alt", "ast", "anc", "abdomen", "thigh", "fatigue", "nausea",
        "headache", "neutropenia", "pneumonitis", "arthralgia", "diarrhoea", "hypocalcaemia", "rash",
        "insurance", "carrier", "policy", "emergency", "street", "city", "state", "zip", "mrn", "ssn", "dob",
        "birth", "first", "last", "middle", "initial", "mi", "global", "development", "science", "sciences",
        "department", "division", "core", "central", "imaging", "management", "services", "service",
        "clinical", "research", "review", "independent", "blinded", "tumor", "tumors", "solid", "advanced",
        "encrypted", "archive", "pgp", "sftp", "aes", "xlsx", "csv", "pdf", "sha", "protected", "health",
        "information", "cumulative", "cut", "off", "agreement", "checksum", "exposure", "drug", "product",
        "investigational", "compound", "fictitious", "building", "suite", "floor", "room",
    };

    private static readonly Regex WordSplit = new Regex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant);

    public static bool IsModelOnly(ResolvedDetection d) =>
        d.Evidence.Count > 0 && d.Evidence.All(e => e.Source == DetectionSource.BertNer);

    public static bool IsGeneric(string value, HashSet<string> extra)
    {
        bool any = false;
        foreach (string w in WordSplit.Split(value))
        {
            if (w.Length == 0) continue;
            any = true;
            if (w.Length == 1 || Generic.Contains(w) || extra.Contains(w)) continue;
            bool digits = true;
            foreach (char c in w) if (!char.IsDigit(c)) { digits = false; break; }
            if (!digits) return false;
        }
        return any;
    }

    /// <summary>Tokens of the rule packs' public terms, used together with the built-in list.</summary>
    public static HashSet<string> TermTokens(IEnumerable<string> allowlistTerms)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string term in allowlistTerms)
            foreach (string w in WordSplit.Split(term))
                if (w.Length > 1) set.Add(w);
        return set;
    }

    public static IReadOnlyList<ResolvedDetection> Clean(string text, IReadOnlyList<ResolvedDetection> detections,
                                                         HashSet<string> allowTokens)
    {
        var result = new List<ResolvedDetection>(detections.Count);
        foreach (var d in detections)
        {
            if (!IsModelOnly(d)) { result.Add(d); continue; }

            // A name never runs over a line break: judge each line of the hit on its own.
            int pos = d.Start;
            while (pos < d.End)
            {
                int nl = text.IndexOf('\n', pos, d.End - pos);
                int end = nl < 0 ? d.End : nl;
                var piece = Trimmed(text, d, pos, end);
                if (piece != null && KeepModelHit(text, piece, allowTokens)) result.Add(piece);
                pos = end + 1;
            }
        }
        return result;
    }

    private static ResolvedDetection? Trimmed(string text, ResolvedDetection d, int start, int end)
    {
        while (start < end && !char.IsLetterOrDigit(text[start])) start++;
        while (end > start && !char.IsLetterOrDigit(text[end - 1])) end--;
        if (end <= start) return null;
        if (start == d.Start && end == d.End) return d;
        return Copy(d, start, end, text);
    }

    private static bool KeepModelHit(string text, ResolvedDetection d, HashSet<string> allowTokens)
    {
        string v = d.Value;
        int letters = 0, upper = 0;
        foreach (char c in v) { if (char.IsLetter(c)) { letters++; if (char.IsUpper(c)) upper++; } }
        if (letters < 2) return false;                                  // "M", "F", "L"
        if (IsGeneric(v, allowTokens)) return false;                    // labels and clinical terms
        bool person = d.EntityType == "PERSON";
        if (!person && d.Confidence < 0.5) return false;                // weak ORG/LOC/MISC guesses
        if (!person && letters <= 4 && upper == letters) return false;  // short acronyms: PGP, BID
        if (InCapsLine(text, d.Start)) return false;                    // banner / heading in capitals
        return true;
    }

    /// <summary>True when the line holding <paramref name="at"/> is written in capitals.</summary>
    private static bool InCapsLine(string text, int at)
    {
        int s = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        int e = text.IndexOf('\n', at);
        if (e < 0) e = text.Length;
        int letters = 0, upper = 0;
        for (int i = s; i < e; i++)
            if (char.IsLetter(text[i])) { letters++; if (char.IsUpper(text[i])) upper++; }
        return letters >= 20 && upper * 10 >= letters * 9;
    }

    // ---------------------------------------------------------------------------------------------
    // Found once, mask everywhere
    // ---------------------------------------------------------------------------------------------

    private static readonly HashSet<string> NoPropagate = new HashSet<string>(StringComparer.Ordinal)
    {
        "DATE", "ZIP", "CREDIT_CARD", "NPI", "DEA", "MISC", "LOC", "LOCATION", "ORG", "DRUG",
    };

    public static IReadOnlyList<ResolvedDetection> Propagate(string text, IReadOnlyList<ResolvedDetection> detections,
                                                             HashSet<string> allowTokens)
    {
        // value -> type, longest values first so "Eleanor M. Vasquez" wins over "Vasquez".
        var terms = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in detections)
        {
            if (d.NeedsReview || NoPropagate.Contains(d.EntityType)) continue;
            string v = d.Value.Trim();
            if (v.Length >= 4 && v.Length <= 80 && v.IndexOf('\n') < 0 && !IsGeneric(v, allowTokens) && !terms.ContainsKey(v))
                terms[v] = d.EntityType;

            // Person names: found by a rule or the model, or sitting in a column headed "... Name".
            bool person = d.EntityType == "PERSON" || d.EntityType.EndsWith("NAME", StringComparison.Ordinal) ||
                          d.EntityType.EndsWith("CONTACT", StringComparison.Ordinal) ||
                          d.EntityType.EndsWith("INVESTIGATOR", StringComparison.Ordinal);
            if (!person) continue;
            // Surname: the last capitalised word of a multi-word name.
            var words = Regex.Matches(v, @"[\p{L}][\p{L}'’-]+");
            if (words.Count < 2) continue;
            string last = words[words.Count - 1].Value;
            if (last.Length >= 4 && char.IsUpper(last[0]) && !IsGeneric(last, allowTokens) &&
                !Credentials.Contains(last) && !terms.ContainsKey(last))
                terms[last] = "PERSON";
        }
        if (terms.Count == 0) return detections;

        var covered = new System.Collections.BitArray(text.Length + 1);
        foreach (var d in detections)
            for (int i = Math.Max(0, d.Start); i < d.End && i < text.Length; i++) covered[i] = true;
        var added = new List<ResolvedDetection>();
        foreach (var term in terms.OrderByDescending(t => t.Key.Length).ThenBy(t => t.Key, StringComparer.Ordinal))
        {
            int from = 0;
            while (true)
            {
                int at = text.IndexOf(term.Key, from, StringComparison.Ordinal);
                if (at < 0) break;
                int end = at + term.Key.Length;
                from = end;
                bool wordStart = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
                bool wordEnd = end == text.Length || !char.IsLetterOrDigit(text[end]);
                if (!wordStart || !wordEnd) continue;
                bool taken = false;
                for (int i = at; i < end; i++) if (covered[i]) { taken = true; break; }
                if (taken) continue;
                for (int i = at; i < end; i++) covered[i] = true;
                added.Add(new ResolvedDetection
                {
                    EntityType = term.Value, Start = at, End = end, Value = term.Key,
                    Confidence = 0.9, OcrConfidence = null, NeedsReview = false,
                });
            }
        }
        if (added.Count == 0) return detections;
        return detections.Concat(added).OrderBy(d => d.Start).ThenBy(d => d.End).ToList();
    }

    private static readonly HashSet<string> Credentials = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PhD", "MD", "MSc", "MPH", "MBA", "PharmD", "MBBS", "FACS", "FACP", "Esq",
    };

    public static ResolvedDetection Copy(ResolvedDetection d, int start, int end, string text, string? type = null) =>
        new ResolvedDetection
        {
            EntityType = type ?? d.EntityType,
            Start = start,
            End = end,
            Value = text.Substring(start, end - start),
            Confidence = d.Confidence,
            OcrConfidence = d.OcrConfidence,
            NeedsReview = d.NeedsReview,
            Evidence = d.Evidence,
        };
}
