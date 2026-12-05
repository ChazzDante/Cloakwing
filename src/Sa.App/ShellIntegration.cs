using System.IO;
using Microsoft.Win32;

namespace Cloakwing.App;

/// <summary>
/// File Explorer entries for the current Windows user (HKEY_CURRENT_USER, no administrator rights):
///  - right-click "Review with Cloakwing" on Word, Excel, CSV and text files;
///  - "Cloakwing" in the "Open with" list for those files;
///  - a Send To shortcut that writes a masked copy.
/// None of this changes which app opens the files normally: Word and Excel stay the defaults.
/// </summary>
public static class ShellIntegration
{
    public static readonly string[] Extensions = { ".docx", ".xlsx", ".csv", ".tsv", ".txt", ".md" };
    private const string Verb = "SAReview";
    private const string OldVerb = "Cloakwing";          // the previous version's entry
    private const string DocProgId = "Cloakwing.Document";
    private const string AppKey = @"Software\Classes\Applications\Cloakwing.exe";
    public const string SendToName = "Cloakwing - masked copy.lnk";

    private static string DefaultExe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Cloakwing.exe");
    private static string DefaultSendTo => Environment.GetFolderPath(Environment.SpecialFolder.SendTo);

    public static bool IsRegistered(RegistryKey? root = null)
    {
        root ??= RegistryRoots.User;
        return Extensions.All(ext =>
        {
            using var k = root.OpenSubKey($@"Software\Classes\SystemFileAssociations\{ext}\shell\{Verb}\command");
            return k is not null;
        });
    }

    /// <param name="sendToDir">Where the Send To shortcut goes; null skips the shortcut.</param>
    public static void Register(RegistryKey? root = null, string? exePath = null, string? sendToDir = "")
    {
        root ??= RegistryRoots.User;
        exePath ??= DefaultExe;
        string quoted = "\"" + exePath + "\"";

        foreach (string ext in Extensions)
        {
            string shell = $@"Software\Classes\SystemFileAssociations\{ext}\shell";
            root.DeleteSubKeyTree($@"{shell}\{OldVerb}", throwOnMissingSubKey: false);
            using (var verb = root.CreateSubKey($@"{shell}\{Verb}"))
            {
                verb.SetValue("", "Review with Cloakwing");
                verb.SetValue("Icon", exePath);
            }
            using (var cmd = root.CreateSubKey($@"{shell}\{Verb}\command")) cmd.SetValue("", quoted + " review \"%1\"");

            // "Open with": offered in the list, never made the default.
            using var open = root.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids");
            open.SetValue(DocProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }

        using (var prog = root.CreateSubKey($@"Software\Classes\{DocProgId}")) prog.SetValue("", "Document reviewed with Cloakwing");
        using (var cmd = root.CreateSubKey($@"Software\Classes\{DocProgId}\shell\open\command")) cmd.SetValue("", quoted + " review \"%1\"");

        // The name and icon Explorer shows for the exe in "Open with".
        using (var app = root.CreateSubKey(AppKey)) app.SetValue("FriendlyAppName", "Cloakwing");
        using (var cmd = root.CreateSubKey(AppKey + @"\shell\open\command")) cmd.SetValue("", quoted + " review \"%1\"");
        using (var types = root.CreateSubKey(AppKey + @"\SupportedTypes"))
            foreach (string ext in Extensions) types.SetValue(ext, "");

        if (sendToDir is not null)
            CreateShortcut(Path.Combine(sendToDir.Length == 0 ? DefaultSendTo : sendToDir, SendToName), exePath, "mask",
                           "Write a masked copy with Cloakwing");
    }

    public static void Unregister(RegistryKey? root = null, string? sendToDir = "")
    {
        root ??= RegistryRoots.User;
        foreach (string ext in Extensions)
        {
            string shell = $@"Software\Classes\SystemFileAssociations\{ext}\shell";
            root.DeleteSubKeyTree($@"{shell}\{Verb}", throwOnMissingSubKey: false);
            root.DeleteSubKeyTree($@"{shell}\{OldVerb}", throwOnMissingSubKey: false);
            using var open = root.OpenSubKey($@"Software\Classes\{ext}\OpenWithProgids", writable: true);
            open?.DeleteValue(DocProgId, throwOnMissingValue: false);
        }
        root.DeleteSubKeyTree($@"Software\Classes\{DocProgId}", throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(AppKey, throwOnMissingSubKey: false);
        if (sendToDir is not null)
        {
            string link = Path.Combine(sendToDir.Length == 0 ? DefaultSendTo : sendToDir, SendToName);
            try { File.Delete(link); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* leave it */ }
        }
    }

    /// <summary>A .lnk file, made with the Windows Script Host shell object.</summary>
    private static void CreateShortcut(string linkPath, string target, string arguments, string description)
    {
        Type? type = Type.GetTypeFromProgID("WScript.Shell");
        if (type is null) return;                                   // Script Host switched off by policy
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            dynamic link = shell.CreateShortcut(linkPath);
            link.TargetPath = target;
            link.Arguments = arguments;
            link.Description = description;
            link.IconLocation = target + ",0";
            link.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }
}
