using DocumentFormat.OpenXml.CustomProperties;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.VariantTypes;

namespace Cloakwing.Document;

/// <summary>
/// The masking session a masked copy belongs to, kept as a custom document property, so the copy
/// (or an edited version of it saved by Word or Excel) can be restored without choosing a session.
/// The id is random and says nothing about the content.
/// </summary>
internal static class SessionTag
{
    public const string PropertyName = "CloakwingSession";
    /// <summary>The name used before the rename: still read, so older masked copies restore.</summary>
    private const string LegacyName = "SecureAutomationSession";
    private static bool IsTag(CustomDocumentProperty p) => p.Name?.Value is PropertyName or LegacyName;
    private const string FormatId = "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}";

    public static string? Read(CustomFilePropertiesPart? part)
    {
        try
        {
            return part?.Properties?.Elements<CustomDocumentProperty>()
                       .FirstOrDefault(IsTag)?.VTLPWSTR?.Text;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Xml.XmlException)
        {
            return null;   // a damaged properties part: no tag
        }
    }

    /// <summary>Remove the tag (a restored copy is not a masked copy), keeping other properties.</summary>
    public static void Remove(CustomFilePropertiesPart? part)
    {
        var props = part?.Properties;
        if (props is null) return;
        var tags = props.Elements<CustomDocumentProperty>().Where(IsTag).ToList();
        if (tags.Count == 0) return;
        foreach (var t in tags) t.Remove();
        props.Save();
    }

    /// <summary>Write the tag, keeping any other custom properties.</summary>
    public static void Write(Func<CustomFilePropertiesPart?> get, Func<CustomFilePropertiesPart> add, string sessionId)
    {
        var part = get() ?? add();
        part.Properties ??= new Properties();
        var props = part.Properties;
        foreach (var old in props.Elements<CustomDocumentProperty>().Where(IsTag).ToList())
            old.Remove();
        int next = props.Elements<CustomDocumentProperty>()
                        .Select(p => p.PropertyId?.Value ?? 1).DefaultIfEmpty(1).Max() + 1;
        props.AppendChild(new CustomDocumentProperty(new VTLPWSTR(sessionId))
        {
            FormatId = FormatId,
            PropertyId = Math.Max(2, next),
            Name = PropertyName,
        });
        props.Save();
    }
}
