using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Cloakwing.App;

/// <summary>Where the Word/Excel sidebar stands for one Office app.</summary>
public enum AddinState
{
    /// <summary>Nothing registered for this app.</summary>
    NotRegistered,
    /// <summary>Registered but switched off (how an installer leaves it).</summary>
    Off,
    /// <summary>Loads when the Office app starts.</summary>
    On,
    /// <summary>The user turned it on; Office turned it off again (slow start or a crash).</summary>
    DisabledByOffice,
    /// <summary>On, but Office loads the sidebar from a different copy of Cloakwing.</summary>
    OtherCopy,
}

public sealed record OfficeAppStatus(string App, bool Installed, AddinState State);

public enum OfficeBarKind { None, Offer, Reenable, OtherCopy }

/// <summary>
/// Turns the Word/Excel sidebar on and off for the current Windows user, and tells whether Office
/// has disabled it. Everything is under HKEY_CURRENT_USER: no administrator rights, nothing
/// machine-wide. The registry root is passed in so the logic can be tested in a scratch key.
/// </summary>
public sealed class OfficeIntegration
{
    public const string ProgId = "Cloakwing.OfficeAddIn";
    private const string AddinFile = "Cloakwing.OfficeAddIn.dll";
    private const string OwnKey = @"Software\Cloakwing";
    private static readonly string[] Apps = { "Word", "Excel" };

    private static readonly (string ProgId, string Clsid, string Type, bool Control)[] Classes =
    {
        (ProgId, "{7B0E6C52-3C1A-4F6B-9E2D-5A1C8D4F2B10}", "Cloakwing.OfficeAddIn.Connect", false),
        ("Cloakwing.ReviewPane", "{C4A9D1E7-82B3-4E5F-A6C0-9D3B7F1E2A44}", "Cloakwing.OfficeAddIn.ReviewPane", true),
    };
    // 64-bit Office reads the first, 32-bit Office the second.
    private static readonly string[] ClsidRoots = { @"Software\Classes\CLSID", @"Software\Classes\Wow6432Node\CLSID" };

    private readonly RegistryKey _user;
    private readonly Func<string, bool> _installed;
    private readonly string _appDir;

    public OfficeIntegration(RegistryKey userRoot, Func<string, bool> isOfficeAppInstalled, string appDir)
    {
        _user = userRoot;
        _installed = isOfficeAppInstalled;
        _appDir = Path.GetFullPath(appDir);
    }

    public static OfficeIntegration ForThisApp() =>
        new(RegistryRoots.User, RegistryRoots.IsOfficeAppInstalled, AppContext.BaseDirectory);

    /// <summary>The sidebar lives in its own folder next to the app.</summary>
    public string AddinDll => Path.Combine(_appDir, "Addin", AddinFile);
    public bool AddinAvailable => File.Exists(AddinDll);

    public IReadOnlyList<OfficeAppStatus> Status() =>
        Apps.Select(app => new OfficeAppStatus(app, _installed(app), StateFor(app))).ToList();

    /// <summary>Which bar the app should show, if any.</summary>
    public static OfficeBarKind BarFor(IReadOnlyList<OfficeAppStatus> status, bool dismissed, bool addinAvailable)
    {
        var installed = status.Where(s => s.Installed).ToList();
        if (installed.Count == 0 || !addinAvailable) return OfficeBarKind.None;
        // Office switching the sidebar off is worth saying even after "Not now".
        if (installed.Any(s => s.State == AddinState.DisabledByOffice)) return OfficeBarKind.Reenable;
        if (dismissed) return OfficeBarKind.None;
        if (installed.Any(s => s.State == AddinState.OtherCopy)) return OfficeBarKind.OtherCopy;
        if (installed.Any(s => s.State == AddinState.On)) return OfficeBarKind.None;   // on where the user wants it
        return OfficeBarKind.Offer;
    }

    private AddinState StateFor(string app)
    {
        using var key = _user.OpenSubKey($@"Software\Microsoft\Office\{app}\Addins\{ProgId}");
        string? codeBase = RegisteredCodeBase();
        if (key is null || codeBase is null) return AddinState.NotRegistered;

        int load = Convert.ToInt32(key.GetValue("LoadBehavior", 0));
        if (DisabledValues(app).Count > 0) return AddinState.DisabledByOffice;
        if (load != 3) return WantedOn ? AddinState.DisabledByOffice : AddinState.Off;
        return SamePath(codeBase, AddinDll) ? AddinState.On : AddinState.OtherCopy;
    }

    /// <summary>Set once the user has asked for the sidebar, so a later switch-off by Office shows.</summary>
    private bool WantedOn
    {
        get { using var k = _user.OpenSubKey(OwnKey); return Convert.ToInt32(k?.GetValue("OfficeAddinEnabled", 0) ?? 0) == 1; }
        set { using var k = _user.CreateSubKey(OwnKey); k.SetValue("OfficeAddinEnabled", value ? 1 : 0, RegistryValueKind.DWord); }
    }

    /// <summary>
    /// Turn the sidebar on in every installed Office app: register this copy's add-in, set it to
    /// load at start-up, and clear Office's "disabled" entry for it (ours only). Word and Excel
    /// read these settings when they start, so they have to be restarted.
    /// </summary>
    public void Enable()
    {
        if (!AddinAvailable) throw new FileNotFoundException("The Word/Excel add-in was not found next to the app.", AddinDll);
        RegisterClasses();
        foreach (string app in Apps.Where(_installed))
        {
            using (var key = _user.CreateSubKey($@"Software\Microsoft\Office\{app}\Addins\{ProgId}"))
            {
                key.SetValue("FriendlyName", "Cloakwing");
                key.SetValue("Description", "Review and mask sensitive information before sharing a document with an LLM.");
                key.SetValue("LoadBehavior", 3, RegistryValueKind.DWord);
            }
            ClearDisabled(app);
        }
        using (var own = _user.CreateSubKey(OwnKey)) own.SetValue("InstallDir", _appDir);   // where the sidebar finds the host
        WantedOn = true;
    }

    /// <summary>
    /// Installer: register this copy's add-in and leave it switched off. An app where the user
    /// already turned the sidebar on (an upgrade) keeps its setting.
    /// </summary>
    public void RegisterOff()
    {
        if (!AddinAvailable) throw new FileNotFoundException("The Word/Excel add-in was not found next to the app.", AddinDll);
        RegisterClasses();
        foreach (string app in Apps.Where(_installed))
        {
            using var key = _user.CreateSubKey($@"Software\Microsoft\Office\{app}\Addins\{ProgId}");
            key.SetValue("FriendlyName", "Cloakwing");
            key.SetValue("Description", "Review and mask sensitive information before sharing a document with an LLM.");
            if (key.GetValue("LoadBehavior") is null) key.SetValue("LoadBehavior", 0, RegistryValueKind.DWord);
        }
        using var own = _user.CreateSubKey(OwnKey);
        own.SetValue("InstallDir", _appDir);
    }

    /// <summary>Uninstall: remove the registration from Word and Excel altogether.</summary>
    public void Unregister()
    {
        foreach (string app in Apps)
            _user.DeleteSubKeyTree($@"Software\Microsoft\Office\{app}\Addins\{ProgId}", throwOnMissingSubKey: false);
        foreach (var c in Classes)
        {
            _user.DeleteSubKeyTree($@"Software\Classes\{c.ProgId}", throwOnMissingSubKey: false);
            foreach (string root in ClsidRoots) _user.DeleteSubKeyTree($@"{root}\{c.Clsid}", throwOnMissingSubKey: false);
        }
        using var own = _user.OpenSubKey(OwnKey, writable: true);
        own?.DeleteValue("InstallDir", throwOnMissingValue: false);
        own?.DeleteValue("OfficeAddinEnabled", throwOnMissingValue: false);
    }

    /// <summary>Switch the sidebar off (it stays registered, so it can be switched on again).</summary>
    public void Disable()
    {
        foreach (string app in Apps)
        {
            using var key = _user.OpenSubKey($@"Software\Microsoft\Office\{app}\Addins\{ProgId}", writable: true);
            key?.SetValue("LoadBehavior", 0, RegistryValueKind.DWord);
        }
        WantedOn = false;
    }

    // ---------------------------------------------------------------------------------------------

    private void RegisterClasses()
    {
        string assemblyName = AssemblyName.GetAssemblyName(AddinDll).FullName;
        // A plain file URL: the .NET loader does not decode %20, so spaces stay as spaces.
        string codeBase = "file:///" + AddinDll.Replace('\\', '/');

        foreach (var c in Classes)
        {
            using (var prog = _user.CreateSubKey($@"Software\Classes\{c.ProgId}")) prog.SetValue("", c.Type);
            using (var progClsid = _user.CreateSubKey($@"Software\Classes\{c.ProgId}\CLSID")) progClsid.SetValue("", c.Clsid);
            foreach (string root in ClsidRoots)
            {
                string path = $@"{root}\{c.Clsid}";
                using (var cls = _user.CreateSubKey(path)) cls.SetValue("", c.Type);
                using (var p = _user.CreateSubKey(path + @"\ProgId")) p.SetValue("", c.ProgId);
                // Marks the class as a .NET component.
                _user.CreateSubKey(path + @"\Implemented Categories\{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}").Dispose();
                if (c.Control) _user.CreateSubKey(path + @"\Control").Dispose();
                using var inproc = _user.CreateSubKey(path + @"\InprocServer32");
                inproc.SetValue("", "mscoree.dll");
                inproc.SetValue("ThreadingModel", "Both");
                inproc.SetValue("Class", c.Type);
                inproc.SetValue("Assembly", assemblyName);
                inproc.SetValue("RuntimeVersion", "v4.0.30319");
                inproc.SetValue("CodeBase", codeBase);
            }
        }
    }

    private string? RegisteredCodeBase()
    {
        using var key = _user.OpenSubKey($@"{ClsidRoots[0]}\{Classes[0].Clsid}\InprocServer32");
        return key?.GetValue("CodeBase") as string;
    }

    private static bool SamePath(string codeBase, string file)
    {
        string a = codeBase.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) ? codeBase.Substring(8) : codeBase;
        return string.Equals(a.Replace('/', '\\').TrimEnd('\\'), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Office's own list of add-ins it switched off, per Office version and app. Each entry is a
    /// binary value holding the add-in's file name; only entries naming our add-in are returned.
    /// </summary>
    private List<(string KeyPath, string ValueName)> DisabledValues(string app)
    {
        var found = new List<(string, string)>();
        using var office = _user.OpenSubKey(@"Software\Microsoft\Office");
        if (office is null) return found;
        foreach (string version in office.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d+\.\d+$")))
            foreach (string list in new[] { "DisabledItems", "CrashingAddinList" })
            {
                string path = $@"Software\Microsoft\Office\{version}\{app}\Resiliency\{list}";
                using var key = _user.OpenSubKey(path);
                if (key is null) continue;
                foreach (string name in key.GetValueNames())
                {
                    string text = key.GetValue(name) switch
                    {
                        byte[] bytes => Encoding.Unicode.GetString(bytes),
                        string s => s,
                        _ => "",
                    };
                    if (text.Contains("Cloakwing.OfficeAddIn", StringComparison.OrdinalIgnoreCase))
                        found.Add((path, name));
                }
            }
        return found;
    }

    private void ClearDisabled(string app)
    {
        foreach (var (path, name) in DisabledValues(app))
        {
            using var key = _user.OpenSubKey(path, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // "Apply now": Word and Excel only pick the change up when they start.
    // ---------------------------------------------------------------------------------------------

    public static IReadOnlyList<Process> RunningOffice() =>
        Process.GetProcessesByName("WINWORD").Concat(Process.GetProcessesByName("EXCEL")).ToList();

    /// <summary>Ask Word and Excel to close, the same as clicking their X: they still offer to save.</summary>
    public static void AskOfficeToClose()
    {
        foreach (var p in RunningOffice())
        {
            try { p.CloseMainWindow(); }
            catch (InvalidOperationException) { /* already gone */ }
            finally { p.Dispose(); }
        }
    }
}

/// <summary>
/// The registry the app writes to. Always the current user's hive; when SA_REGISTRY_SANDBOX names
/// a key, everything goes under that key instead, so tests never touch real Office settings.
/// </summary>
public static class RegistryRoots
{
    public static RegistryKey User { get; } = OpenUser();

    private static RegistryKey OpenUser()
    {
        string? sandbox = Environment.GetEnvironmentVariable("SA_REGISTRY_SANDBOX");
        return string.IsNullOrWhiteSpace(sandbox) ? Registry.CurrentUser : Registry.CurrentUser.CreateSubKey(sandbox);
    }

    public static bool IsSandboxed => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SA_REGISTRY_SANDBOX"));

    /// <summary>Word or Excel is installed when its automation class is registered.</summary>
    public static bool IsOfficeAppInstalled(string app)
    {
        string? fake = Environment.GetEnvironmentVariable("SA_FAKE_OFFICE");      // tests: "Word,Excel" or "none"
        if (fake is not null) return fake.Split(',').Contains(app, StringComparer.OrdinalIgnoreCase);
        using var key = Registry.ClassesRoot.OpenSubKey(app + @".Application\CurVer");
        return key is not null;
    }
}
