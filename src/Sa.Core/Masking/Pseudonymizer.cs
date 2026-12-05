using System.Text;
using Cloakwing.Detection;

namespace Cloakwing.Masking;

/// <summary>
/// Deterministic placeholder generation. The same value gets the same placeholder within a session
/// (via the vault). Built for large files: the session's mappings are loaded once, the output is
/// assembled in a single left-to-right pass, and new mappings are written in one vault transaction.
/// </summary>
public sealed class Pseudonymizer
{
    private readonly Dictionary<string, int> _typeCounters = new();
    private readonly RealisticValueGenerator _realistic = new();

    /// <summary>
    /// Mask <paramref name="text"/> by replacing each approved detection with a placeholder.
    /// Overlapping detections are skipped (the earlier one wins). Returns masked text + mappings.
    /// </summary>
    public MaskResult Mask(string text, IReadOnlyList<ResolvedDetection> detections,
                           string sessionId, string maskStyle, IVault vault)
    {
        var style = maskStyle == "realistic" ? PlaceholderStyle.Realistic : PlaceholderStyle.Token;

        // Everything this session already mapped, so repeated saves reuse the same placeholders.
        var known = new Dictionary<(string Type, string Value), string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in vault.ListMappings(sessionId))
        {
            known[(m.EntityType, m.Value)] = m.Placeholder;
            used.Add(m.Placeholder);
        }

        var sb = new StringBuilder(text.Length + detections.Count * 4);
        var mappings = new List<PlaceholderMapping>(detections.Count);
        int pos = 0;

        using (vault.BeginBatch())
        {
            foreach (var det in detections.OrderBy(d => d.Start))
            {
                if (det.Start < pos) continue;

                if (IsIrreversible(det.EntityType))
                {
                    // Card numbers are blacked out for good: no numbered token, nothing in the
                    // vault, nothing to restore later.
                    sb.Append(text, pos, det.Start - pos).Append(RedactedCard);
                    pos = det.End;
                    mappings.Add(new PlaceholderMapping(RedactedCard, "", det.EntityType, det.Start, det.End));
                    continue;
                }

                if (!known.TryGetValue((det.EntityType, det.Value), out var placeholder))
                {
                    placeholder = NewPlaceholder(det, sessionId, style, used);
                    vault.StoreMapping(sessionId, det.Value, det.EntityType, placeholder);
                    known[(det.EntityType, det.Value)] = placeholder;
                    used.Add(placeholder);
                }

                sb.Append(text, pos, det.Start - pos).Append(placeholder);
                pos = det.End;
                mappings.Add(new PlaceholderMapping(placeholder, det.Value, det.EntityType, det.Start, det.End));
            }
        }

        sb.Append(text, pos, text.Length - pos);
        return new MaskResult(sb.ToString(), mappings);
    }

    public const string RedactedCard = "[CARD_REDACTED]";

    /// <summary>Types that are removed for good and never written to the vault.</summary>
    public static bool IsIrreversible(string entityType) => entityType == "CREDIT_CARD";

    private string NewPlaceholder(ResolvedDetection det, string sessionId, PlaceholderStyle style, HashSet<string> used)
    {
        if (style == PlaceholderStyle.Realistic)
        {
            string candidate = _realistic.Generate(det.EntityType, det.Value, det.Confidence);
            // A fake value equal to the original would leave it unmasked, and one already in use
            // could not be restored unambiguously. Either way, fall back to a token.
            if (candidate != det.Value && !used.Contains(candidate)) return candidate;
        }

        string token;
        do { token = TokenPlaceholder(sessionId, det.EntityType); } while (used.Contains(token));
        return token;
    }

    private string TokenPlaceholder(string sessionId, string entityType)
    {
        // Numbering restarts per session, so every document starts at [TYPE_1].
        string key = sessionId + "|" + entityType;
        int n = _typeCounters.TryGetValue(key, out var c) ? c + 1 : 1;
        _typeCounters[key] = n;
        return $"[{entityType}_{n}]";
    }
}

public sealed record MaskResult(string MaskedText, IReadOnlyList<PlaceholderMapping> Mappings);

/// <summary>
/// A placeholder → original mapping produced during masking (used for rehydration, audit, and
/// write-back). Start/End are the original text offsets of the masked value.
/// </summary>
public sealed record PlaceholderMapping(string Placeholder, string Original, string EntityType, int Start, int End);
