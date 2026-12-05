namespace Cloakwing;

/// <summary>
/// Statutory disclaimers surfaced in the UI (first-run/About dialog) and in documentation.
/// Full text lives in <c>legal/DISCLAIMER.md</c>, which is bundled with the application.
/// </summary>
public static class Disclaimers
{
    public const string MaskingRisk =
        "Masking and pseudonymization reduce but do not eliminate re-identification risk. " +
        "Quasi-identifiers, rare conditions, and small populations can still allow re-identification.";

    public const string OcrLimitation =
        "Optical character recognition can miss or misread text, especially handwriting, " +
        "signatures, stamps, and poor-quality scans.";

    public const string HumanReview =
        "Automated masking is not a substitute for human review. Review all detections and " +
        "output before sharing.";

    public const string NotProfessionalAdvice =
        "This software is not a medical, legal, or regulatory service and does not provide " +
        "medical, legal, or compliance advice.";

    public const string NoComplianceGuarantee =
        "This software supports, but does not by itself ensure, compliance with HIPAA, GDPR, " +
        "21 CFR Part 11, EU Annex 11, or GxP. Validate the software for your intended use.";

    public static readonly string Full =
        string.Join("\n\n", MaskingRisk, OcrLimitation, HumanReview,
                           NotProfessionalAdvice, NoComplianceGuarantee);
}
