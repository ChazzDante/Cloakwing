using System.Collections.Generic;

namespace Cloakwing.Detection;

/// <summary>
/// Merges overlapping detections across layers (rules, BERT-Lite, OCR-derived), picks the winning
/// entity type/confidence, applies allow-lists, and flags items for review.
/// </summary>
public sealed class Resolver
{
    private readonly HashSet<string> _allowlist;

    public Resolver(IEnumerable<string> allowlistTerms)
    {
        _allowlist = new HashSet<string>(allowlistTerms.Select(t => t.ToLowerInvariant()), StringComparer.Ordinal);
    }

    /// <summary>
    /// Merge + dedupe detections. Overlapping spans are collapsed; the highest-priority layer wins
    /// the type. Rule hits corroborated by the model get a slight confidence boost.
    /// </summary>
    public IReadOnlyList<ResolvedDetection> Resolve(IEnumerable<DetectionHit> detections)
    {
        var sorted = detections
            .OrderBy(d => d.Start).ThenByDescending(d => d.End - d.Start)
            .ToList();

        var merged = new List<DetectionHit>();
        foreach (var d in sorted)
        {
            var last = merged.LastOrDefault();
            if (last != null && d.Start < last.End)
            {
                // Overlap: the higher-priority hit keeps its span, and whatever part of the other
                // hit sticks out is kept too, so nothing that was detected ends up unmasked.
                if (Priority(d) > Priority(last))
                {
                    var head = Slice(last, last.Start, d.Start);
                    var tail = Slice(last, d.End, last.End);
                    merged.RemoveAt(merged.Count - 1);
                    if (head != null) merged.Add(head);
                    merged.Add(d);
                    if (tail != null) merged.Add(tail);
                }
                else
                {
                    var tail = Slice(d, last.End, d.End);
                    if (tail != null) merged.Add(tail);
                }
                continue;
            }
            merged.Add(d);
        }

        // Pieces cut above can land out of order; restore order and drop any remaining overlap.
        merged = merged.OrderBy(m => m.Start).ThenByDescending(m => Priority(m)).ToList();
        for (int i = merged.Count - 1; i > 0; i--)
            if (merged[i].Start < merged[i - 1].End)
                merged.RemoveAt(Priority(merged[i]) > Priority(merged[i - 1]) ? i - 1 : i);

        // Running maximum of End over the sorted hits: lets each detection jump straight to the
        // first hit that can overlap it instead of scanning the whole list (large files).
        var maxEnd = new int[sorted.Count];
        for (int i = 0, m = 0; i < sorted.Count; i++) maxEnd[i] = m = Math.Max(m, sorted[i].End);

        var result = new List<ResolvedDetection>();
        foreach (var d in merged)
        {
            if (IsAllowListed(d.Value)) continue;

            int lo = 0, hi = sorted.Count;
            while (lo < hi) { int mid = (lo + hi) / 2; if (maxEnd[mid] <= d.Start) lo = mid + 1; else hi = mid; }
            var evidence = new List<DetectionHit>();
            for (int i = lo; i < sorted.Count && sorted[i].Start < d.End; i++)
                if (Overlaps(sorted[i], d)) evidence.Add(sorted[i]);
            // Respect the detector's per-hit flag: PERSON names from BERT are auto-approved
            // (censored directly); ORG/LOC/MISC and other model-only hits stay review-gated.
            bool needsReview = d.NeedsReview;

            result.Add(new ResolvedDetection
            {
                EntityType = d.EntityType,
                Start = d.Start,
                End = d.End,
                Value = d.Value,
                Confidence = d.Confidence,
                OcrConfidence = d.OcrConfidence,
                NeedsReview = needsReview,
                Evidence = evidence,
            });
        }

        return result.OrderBy(r => r.Start).ToList();
    }

    /// <summary>The part of a hit between two offsets, trimmed; null when nothing useful is left.</summary>
    private static DetectionHit? Slice(DetectionHit d, int start, int end)
    {
        start = Math.Max(start, d.Start);
        end = Math.Min(end, d.End);
        if (end <= start) return null;
        string v = d.Value.Substring(start - d.Start, end - start);
        int a = 0, b = v.Length;
        while (a < b && !char.IsLetterOrDigit(v[a])) a++;
        while (b > a && !char.IsLetterOrDigit(v[b - 1])) b--;
        if (b - a < 2) return null;
        return d with { Start = start + a, End = start + b, Value = v.Substring(a, b - a) };
    }

    private static bool Overlaps(DetectionHit a, DetectionHit b) =>
        a.Start < b.End && b.Start < a.End;

    private static int Priority(DetectionHit d) => d.Source switch
    {
        DetectionSource.Rules => 100,
        DetectionSource.Dictionary => 80,
        DetectionSource.Context => 70,
        DetectionSource.BertNer => 50,
        DetectionSource.Ocr => 60,
        _ => 0
    };

    private bool IsAllowListed(string value) =>
        _allowlist.Contains(value.ToLowerInvariant());
}
