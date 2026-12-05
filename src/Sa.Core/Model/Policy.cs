using Cloakwing.Model;

namespace Cloakwing.Model;

/// <summary>
/// An effective masking policy: a named, versioned selection of rule packs plus behavior flags.
/// Admin-locked policies cannot be edited by non-admin users (enforced in the service layer).
/// </summary>
public sealed class Policy
{
    public string Name { get; set; } = "default-hipaa";
    public string Version { get; set; } = "1.0.0";
    public IReadOnlyList<string> RulePackIds { get; set; } = Array.Empty<string>();
    public bool AutoApproveRules { get; set; } = true;      // rule-only high-confidence hits
    public bool AllowModelOnlyAuto { get; set; }            // default false (ML stays review-gated)
    public string MaskStyle { get; set; } = "token";        // token | realistic
    public int ExpiryDays { get; set; } = 30;               // vault retention
    public bool AdminLocked { get; set; }
    public bool DrawLabelsOnRedaction { get; set; } = true; // e.g. [PERSON_A] in blackout box
    public int RedactionPaddingPx { get; set; } = 2;

    /// <summary>
    /// Determinism unit: SHA-256 of policy version + normalized rule-pack content + engine version +
    /// model hashes + tessdata hashes. Recorded in every audit entry.
    /// </summary>
    public string? Fingerprint { get; set; }
}
