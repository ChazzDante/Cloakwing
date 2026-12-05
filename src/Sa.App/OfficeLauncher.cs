using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Cloakwing.App;

/// <summary>
/// Opens a document in Word or Excel themselves, never in "whatever Windows opens this type
/// with". When no default app is set for .docx, Windows uses the app last picked in "Open with",
/// which can be Cloakwing; handing the file to the shell then starts this app again,
/// which hands it on again, in a loop. So the Office program is looked up and started directly,
/// and the same file is never sent twice within a few seconds.
/// </summary>
public static class OfficeLauncher
{
    private static readonly Dictionary<string, DateTime> Recent = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(15);

    public static string ExeName(string app) => app == "Word" ? "WINWORD.EXE" : "EXCEL.EXE";
    private static string ProgId(string app) => app == "Word" ? "Word.Document.12" : "Excel.Sheet.12";

    /// <summary>
    /// The Word or Excel program, or null. Looked up in "App Paths" (where Office records itself),
    /// then in Office's own document class. Anything that is not WINWORD.EXE / EXCEL.EXE, this app
    /// included, is refused.
    /// </summary>
    public static string? Resolve(string app, Func<string, string?> appPath, Func<string, string?> openCommand, string selfExe)
    {
        foreach (string? candidate in new[] { appPath(ExeName(app)), ExeFromCommand(openCommand(ProgId(app))) })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string exe = candidate.Trim().Trim('"');
            if (!string.Equals(Path.GetFileName(exe), ExeName(app), StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(Path.GetFullPath(exe), Path.GetFullPath(selfExe), StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    /// <summary>"C:\...\WINWORD.EXE" /n "%1"  ->  C:\...\WINWORD.EXE</summary>
    public static string? ExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string c = command.Trim();
        if (c.StartsWith('"'))
        {
            int end = c.IndexOf('"', 1);
            return end > 1 ? c.Substring(1, end - 1) : null;
        }
        int exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? c.Substring(0, exe + 4) : null;
    }

    /// <summary>True when this file was sent to Office a moment ago (a repeat request is ignored).</summary>
    public static bool SentRecently(string path, DateTime now)
    {
        lock (Recent)
        {
            if (Recent.TryGetValue(Path.GetFullPath(path), out var when) && now - when < Debounce) return true;
            Recent[Path.GetFullPath(path)] = now;
            return false;
        }
    }

    /// <summary>Start Word or Excel with the file. Returns null on success, else a message for the user.</summary>
    public static string? Open(string app, string path)
    {
        if (SentRecently(path, DateTime.UtcNow)) return null;
        string? exe = Resolve(app, AppPathFromRegistry, OpenCommandFromRegistry,
                              Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Cloakwing.exe"));
        if (exe is null) return $"{app} was not found on this computer.";
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { path } });
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return $"Could not start {app}: {ex.Message}";
        }
    }

    private static string? AppPathFromRegistry(string exeName)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            if (key?.GetValue("") is string value) return value;
        }
        return null;
    }

    private static string? OpenCommandFromRegistry(string progId)
    {
        using var key = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\Open\command");
        return key?.GetValue("") as string;
    }
}
