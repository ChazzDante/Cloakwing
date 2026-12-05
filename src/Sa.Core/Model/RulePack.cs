namespace Cloakwing.Model;

/// <summary>
/// In-memory representation of a rule pack (see docs/02-rule-pack-schema.md).
/// Serialized from JSON/YAML by <see cref="RulePackLoader"/>.
/// </summary>
public sealed class RulePack
{
    public int SchemaVersion { get; set; } = 1;
    public string PackId { get; set; } = "";
    public string PackVersion { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string MinEngineVersion { get; set; } = "1.0.0";
    public List<string> Locales { get; set; } = new();

    public Allowlist Allowlists { get; set; } = new();
    public List<DictionaryRule> Dictionaries { get; set; } = new();
    public List<DetectorRule> Detectors { get; set; } = new();
    public List<ContextRule> ContextRules { get; set; } = new();
    public List<EntityTypeDef> EntityTypes { get; set; } = new();

    /// <summary>SHA-256 of the pack file (set by the loader, not read from the file).</summary>
    [YamlDotNet.Serialization.YamlIgnore] public string ContentHash { get; set; } = "";
    /// <summary>True when the pack was checked against a lock file.</summary>
    [YamlDotNet.Serialization.YamlIgnore] public bool Locked { get; set; }
}

public sealed class Allowlist
{
    public List<string> PublicTerms { get; set; } = new();
    public string? File { get; set; }
}

public sealed class DictionaryRule
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public bool CaseSensitive { get; set; }
    public string Match { get; set; } = "word_boundary"; // word_boundary | substring | exact
    public string EntityType { get; set; } = "";
    public string Category { get; set; } = "";
    public bool AutoApprove { get; set; }                 // false => flagged for review
}

public sealed class DetectorRule
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string Category { get; set; } = "";
    public string Source { get; set; } = "regex"; // regex | dictionary | context | checksum | composite
    public int Priority { get; set; } = 50;
    public double Confidence { get; set; } = 0.9;
    public string Description { get; set; } = "";

    public RegexSpec? Regex { get; set; }
    public ContextSpec? Context { get; set; }
    public OcrTolerantSpec? OcrTolerant { get; set; }
    public PolicySpec Policy { get; set; } = new();
}

public sealed class RegexSpec
{
    public List<string> Patterns { get; set; } = new();
    public List<string> Flags { get; set; } = new();
    public string? ValidateChecksum { get; set; }
    public List<string> Validators { get; set; } = new();
}

public sealed class ContextSpec
{
    public List<string> Require { get; set; } = new();   // any-of keywords
    public int WindowBefore { get; set; } = 40;
    public int WindowAfter { get; set; } = 12;
    public string Mode { get; set; } = "boost_or_require"; // boost_only | require | boost_or_require
    public double Boost { get; set; }
}

public sealed class OcrTolerantSpec
{
    public bool Enabled { get; set; }
    public Dictionary<string, string> Confusions { get; set; } = new();
    public bool AllowBrokenWhitespace { get; set; }
    public List<string> ExtraPatterns { get; set; } = new();
}

public sealed class PolicySpec
{
    public bool AutoApprove { get; set; } = true;
    public string MaskStyle { get; set; } = "token"; // token | realistic | shift_date
    public string? MaskFormat { get; set; }
}

public sealed class ContextRule
{
    public string Id { get; set; } = "";
    public string EntityType { get; set; } = "";
    public List<string> Keywords { get; set; } = new();
    public int WindowAfter { get; set; } = 24;
    public bool CaseSensitive { get; set; }
    public string? Pattern { get; set; }
    public double Confidence { get; set; } = 0.85;
}

public sealed class EntityTypeDef
{
    public string Type { get; set; } = "";
    public string Label { get; set; } = "";
    public string Category { get; set; } = "";
    public string Risk { get; set; } = "medium";
}
