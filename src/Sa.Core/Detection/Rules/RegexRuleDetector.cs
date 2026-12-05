using System.Text.RegularExpressions;
using Cloakwing.Model;

namespace Cloakwing.Detection.Rules;

/// <summary>
/// Deterministic regex + checksum detector. The validated core of the engine.
/// For OCR text, expands each pattern via <see cref="OcrTolerantMatcher"/>.
/// </summary>
public sealed class RegexRuleDetector : IDetector
{
    public string Name => "rules_engine";

    private sealed record Compiled(DetectorRule Rule, Regex Native, Regex? Ocr);

    private readonly List<Compiled> _rules;

    public RegexRuleDetector(IEnumerable<DetectorRule> rules)
    {
        _rules = new List<Compiled>();
        foreach (var rule in rules)
        {
            if (rule.Regex is null || rule.Regex.Patterns.Count == 0) continue;

            var flags = RegexFlags(rule.Regex.Flags);
            var native = new Regex(rule.Regex.Patterns[0], flags, TimeSpan.FromSeconds(2));

            Regex? ocr = null;
            if (rule.OcrTolerant?.Enabled == true)
            {
                var ocrPattern = OcrTolerantMatcher.Expand(
                    rule.Regex.Patterns[0], rule.OcrTolerant.Confusions, rule.OcrTolerant.AllowBrokenWhitespace);
                ocr = new Regex(ocrPattern, flags | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
            }

            _rules.Add(new Compiled(rule, native, ocr));
        }
    }

    public IEnumerable<DetectionHit> Detect(string text, DetectionContext context)
    {
        foreach (var compiled in _rules)
        {
            var regex = context.IsOcrText && compiled.Ocr is not null ? compiled.Ocr : compiled.Native;
            foreach (Match m in regex.Matches(text))
            {
                if (!m.Success || m.Length == 0) continue;
                var value = m.Value;

                // Apply validators; any Invalid rejects the candidate.
                bool rejected = false;
                foreach (var v in ValidatorsFor(compiled.Rule))
                {
                    var verdict = v(value);
                    if (verdict == ValidatorVerdict.Invalid) { rejected = true; break; }
                }
                if (rejected) continue;

                // Context: a rule may require (or be boosted by) a nearby keyword. This is what
                // stops broad patterns (e.g. lot/batch "A-Z0-9{4,12}") from over-masking numbers.
                double confidence = compiled.Rule.Confidence;
                var ctx = compiled.Rule.Context;
                if (ctx is not null && ctx.Require.Count > 0)
                {
                    string window = Window(text, m.Index, m.Length, ctx.WindowBefore, ctx.WindowAfter);
                    bool hasKeyword = ctx.Require.Any(k => window.Contains(k, StringComparison.OrdinalIgnoreCase));

                    if (ctx.Mode == "require" && !hasKeyword)
                        continue; // reject — keyword not present
                    if (hasKeyword)
                        confidence = Math.Min(1.0, confidence + ctx.Boost);
                }

                yield return new DetectionHit
                {
                    EntityType = compiled.Rule.EntityType,
                    Start = m.Index,
                    End = m.Index + m.Length,
                    Value = value,
                    Source = DetectionSource.Rules,
                    Confidence = confidence,
                    NeedsReview = !compiled.Rule.Policy.AutoApprove,
                    RuleId = compiled.Rule.Id,
                };
            }
        }
    }

    private static IEnumerable<Func<string, ValidatorVerdict>> ValidatorsFor(DetectorRule rule)
    {
        foreach (var id in rule.Regex?.Validators ?? new List<string>())
        {
            var v = CheckSumValidators.Resolve(id);
            if (v is not null) yield return v;
        }
        var direct = CheckSumValidators.Resolve(rule.Regex?.ValidateChecksum);
        if (direct is not null) yield return direct;
    }

    private static string Window(string text, int index, int length, int before, int after)
    {
        int start = Math.Max(0, index - before);
        int end = Math.Min(text.Length, index + length + after);
        return text[start..end];
    }

    private static RegexOptions RegexFlags(IEnumerable<string> flags)
    {
        var options = RegexOptions.None;
        foreach (var f in flags)
        {
            options |= f.ToLowerInvariant() switch
            {
                "ignorecase" => RegexOptions.IgnoreCase,
                "multiline" => RegexOptions.Multiline,
                "singleline" => RegexOptions.Singleline,
                _ => RegexOptions.None
            };
        }
        return options;
    }
}
