using System.Text.RegularExpressions;
using Cloakwing.Model;

namespace Cloakwing.Detection.Rules;

/// <summary>
/// Keyword-proximity detector. Raises confidence (or requires a keyword) when a candidate pattern
/// appears near a context keyword (e.g. "Lot#", "Patient:", "Subject ID").
/// </summary>
public sealed class ContextRuleDetector : IDetector
{
    public string Name => "context_rules";

    private sealed record Ctx(ContextRule Rule, Regex? Pattern);

    private readonly List<Ctx> _rules;

    public ContextRuleDetector(IEnumerable<ContextRule> rules)
    {
        _rules = rules.Select(r => new Ctx(
            r,
            string.IsNullOrEmpty(r.Pattern)
                ? null
                : new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))
        )).ToList();
    }

    public IEnumerable<DetectionHit> Detect(string text, DetectionContext context)
    {
        foreach (var ctx in _rules)
        {
            if (ctx.Pattern is null) continue;

            foreach (Match m in ctx.Pattern.Matches(text))
            {
                int windowStart = Math.Max(0, m.Index - 24);
                int windowLen = Math.Min(text.Length - windowStart, 24 + ctx.Rule.WindowAfter + m.Length);
                var window = text.Substring(windowStart, windowLen);

                bool hasKeyword = ctx.Rule.Keywords.Any(k =>
                    window.Contains(k, ctx.Rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
                if (!hasKeyword) continue;

                yield return new DetectionHit
                {
                    EntityType = ctx.Rule.EntityType,
                    Start = m.Index,
                    End = m.Index + m.Length,
                    Value = m.Value,
                    Source = DetectionSource.Context,
                    Confidence = ctx.Rule.Confidence,
                    NeedsReview = false,
                    RuleId = ctx.Rule.Id,
                };
            }
        }
    }
}
