using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Cloakwing.App;

/// <summary>
/// What the installer sets up for the current Windows user, and takes away again on uninstall.
/// The MSI copies the files and then runs the app with --install-integration; everything here is
/// under HKEY_CURRENT_USER, so no administrator rights are needed.
///
///  - the Word/Excel sidebar, registered but switched OFF (the app's first-run bar turns it on);
///  - the File Explorer entries and the Send To shortcut;
///  - the host starting at sign-in;
///  - &lt;install folder&gt;\bin on the user's PATH, for the "cloakwing" and "cloakwing-mcp" commands.
///
/// Uninstall removes all of it. The vault and the audit log are the user's data and stay unless
/// the user asked for them to be deleted.
/// </summary>
public static class InstallIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "CloakwingHost";
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <param name="touchProfile">False in tests: no Send To shortcut, no PATH broadcast, no process or data changes.</param>
    public static void Install(RegistryKey root, string appDir, Func<string, bool> isOfficeAppInstalled, bool touchProfile)
    {
        appDir = Path.GetFullPath(appDir).TrimEnd('\\');
        bool officeWasOn = RemoveSecureAutomation(root, touchProfile);
        var office = new OfficeIntegration(root, isOfficeAppInstalled, appDir);
        if (office.AddinAvailable)
        {
            office.RegisterOff();
            if (officeWasOn) office.Enable();   // the sidebar was on before the rename: keep it on
        }

        ShellIntegration.Register(root, Path.Combine(appDir, "Cloakwing.exe"), touchProfile ? "" : null);

        using (var run = root.CreateSubKey(RunKey))
            run.SetValue(RunName, "\"" + Path.Combine(appDir, "Sa.Host.exe") + "\"");

        SetOnPath(root, Path.Combine(appDir, "bin"), add: true);
        if (touchProfile) BroadcastEnvironmentChange();
    }

    public static void Uninstall(RegistryKey root, string appDir, bool deleteData, bool touchProfile)
    {
        appDir = Path.GetFullPath(appDir).TrimEnd('\\');
        if (touchProfile) StopProcessesFrom(appDir);

        new OfficeIntegration(root, _ => true, appDir).Unregister();
        ShellIntegration.Unregister(root, touchProfile ? "" : null);

        using (var run = root.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue(RunName, throwOnMissingValue: false);

        SetOnPath(root, Path.Combine(appDir, "bin"), add: false);
        if (touchProfile) BroadcastEnvironmentChange();

        if (deleteData && touchProfile)
        {
            // The vault, the audit log and the app's settings. Only on request: the audit trail
            // is a record the user may be required to keep.
            foreach (string name in new[] { "Cloakwing", "SecureAutomation" })
            {
                string data = Path.Combine(LocalAppData, name);
                try { if (Directory.Exists(data)) Directory.Delete(data, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: leave it */ }
            }
        }
    }

    /// <summary>
    /// Upgrading a copy installed under the old name (Secure Automation): the MSI swaps the files
    /// but leaves that copy's per-user entries behind, pointing at files that are gone. Remove them.
    /// Returns true if the old Word/Excel sidebar was switched on, so the new one can be too.
    /// </summary>
    public static bool RemoveSecureAutomation(RegistryKey root, bool touchProfile)
    {
        const string old = "SecureAutomation";
        bool officeWasOn = false;
        foreach (string app in new[] { "Word", "Excel" })
        {
            string addin = $@"Software\Microsoft\Office\{app}\Addins\{old}.OfficeAddIn";
            using (var k = root.OpenSubKey(addin))
                if (k is not null && Convert.ToInt32(k.GetValue("LoadBehavior", 0)) == 3) officeWasOn = true;
            root.DeleteSubKeyTree(addin, throwOnMissingSubKey: false);
        }
        // The COM class ids did not change: Cloakwing registers them again for its own add-in.
        foreach (string progId in new[] { old + ".OfficeAddIn", old + ".ReviewPane", old + ".Document" })
            root.DeleteSubKeyTree($@"Software\Classes\{progId}", throwOnMissingSubKey: false);
        foreach (string ext in ShellIntegration.Extensions)
        {
            using var open = root.OpenSubKey($@"Software\Classes\{ext}\OpenWithProgids", writable: true);
            open?.DeleteValue(old + ".Document", throwOnMissingValue: false);
        }
        root.DeleteSubKeyTree($@"Software\Classes\Applications\{old}.App.exe", throwOnMissingSubKey: false);
        root.DeleteSubKeyTree($@"Software\{old}", throwOnMissingSubKey: false);
        using (var run = root.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue(old + "Host", throwOnMissingValue: false);
        SetOnPath(root, Path.Combine(LocalAppData, "Programs", old, "bin"), add: false);
        if (touchProfile)
        {
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "Secure Automation - masked copy.lnk");
            try { File.Delete(link); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* leave it */ }
        }
        return officeWasOn;
    }

    public static bool HostStartsAtSignIn(RegistryKey root)
    {
        using var run = root.OpenSubKey(RunKey);
        return run?.GetValue(RunName) is string;
    }

    /// <summary>Add or remove one folder on the user's PATH, leaving every other entry as it was.</summary>
    private static void SetOnPath(RegistryKey root, string folder, bool add)
    {
        using var env = root.CreateSubKey("Environment");
        string current = env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        parts.RemoveAll(p => string.Equals(p.Trim().TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase));
        if (add) parts.Add(folder);
        string updated = string.Join(";", parts);
        if (updated == current) return;
        if (updated.Length == 0) env.DeleteValue("Path", throwOnMissingValue: false);
        else env.SetValue("Path", updated, RegistryValueKind.ExpandString);
    }

    private static void StopProcessesFrom(string appDir)
    {
        int self = Environment.ProcessId;
        foreach (string name in new[] { "Sa.Host", "cloakwing-mcp", "Cloakwing" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (p.Id == self) continue;
                    string? path = p.MainModule?.FileName;
                    if (path is null || !path.StartsWith(appDir + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                finally { p.Dispose(); }
            }
    }

    // Tell Explorer and new consoles that the user's environment changed.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    private static void BroadcastEnvironmentChange() =>
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 2000, out _);
}
