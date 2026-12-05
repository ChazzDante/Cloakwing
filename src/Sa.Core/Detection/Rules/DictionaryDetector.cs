using System.Text.RegularExpressions;
using Cloakwing.Model;

namespace Cloakwing.Detection.Rules;

/// <summary>
/// Org-editable term lists (sponsor names, compound codes, employees, sites, products).
/// Terms are loaded from a bundled UTF-8 file (one per line). No network access.
/// </summary>
public sealed class DictionaryDetector : IDetector
{
    public string Name => "dictionary";

    private sealed record Entry(string Term, DictionaryRule Rule, Regex Matcher);

    private readonly List<Entry> _entries;

    public DictionaryDetector(IEnumerable<DictionaryRule> rules, string baseDir)
    {
        _entries = new List<Entry>();
        foreach (var rule in rules)
        {
            if (string.IsNullOrEmpty(rule.Path)) continue;
            var fullPath = Path.Combine(baseDir, rule.Path);
            if (!File.Exists(fullPath)) continue;

            foreach (var line in File.ReadLines(fullPath))
            {
                var term = line.Trim();
                if (term.Length == 0 || term[0] == '#') continue;
                _entries.Add(new Entry(term, rule, BuildMatcher(term, rule)));
            }
        }
    }

    public IEnumerable<DetectionHit> Detect(string text, DetectionContext context)
    {
        foreach (var entry in _entries)
        {
            foreach (Match m in entry.Matcher.Matches(text))
            {
                yield return new DetectionHit
                {
                    EntityType = entry.Rule.EntityType,
                    Start = m.Index,
                    End = m.Index + m.Length,
                    Value = m.Value,
                    Source = DetectionSource.Dictionary,
                    Confidence = 0.85,
                    NeedsReview = !entry.Rule.AutoApprove,
                    RuleId = entry.Rule.Id,
                };
            }
        }
    }

    private static Regex BuildMatcher(string term, DictionaryRule rule)
    {
        string pattern = rule.Match switch
        {
            "substring" => Regex.Escape(term),
            "exact" => "^" + Regex.Escape(term) + "$",
            _ => @"\b" + Regex.Escape(term) + @"\b",
        };
        var options = RegexOptions.None;
        if (!rule.CaseSensitive) options |= RegexOptions.IgnoreCase;
        return new Regex(pattern, options, TimeSpan.FromSeconds(2));
    }
}
