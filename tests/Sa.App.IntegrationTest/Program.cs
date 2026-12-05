using System.Text;
using Microsoft.Win32;
using Cloakwing.App;

// Sa.App.IntegrationTest <app-dir>     (the folder that holds Addin\Cloakwing.OfficeAddIn.dll)
string appDir = Path.GetFullPath(args[0]);
string sandboxPath = @"Software\Cloakwing\TestHive\" + Guid.NewGuid().ToString("N");
string sendTo = Path.Combine(Path.GetTempPath(), "sa-sendto-" + Guid.NewGuid().ToString("N"));
int failed = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine((ok ? "  ok   " : "  FAIL ") + name + (ok || detail.Length == 0 ? "" : " - " + detail));
    if (!ok) failed++;
}
string States(OfficeIntegration o) => string.Join(",", o.Status().Select(s => s.App + "=" + (s.Installed ? s.State.ToString() : "absent")));
OfficeBarKind Bar(OfficeIntegration o, bool dismissed = false) => OfficeIntegration.BarFor(o.Status(), dismissed, o.AddinAvailable);

var root = Registry.CurrentUser.CreateSubKey(sandboxPath);
try
{
    const string Addins = @"Software\Microsoft\Office\{0}\Addins\Cloakwing.OfficeAddIn";
    const string Inproc = @"Software\Classes\CLSID\{7B0E6C52-3C1A-4F6B-9E2D-5A1C8D4F2B10}\InprocServer32";
    var both = new OfficeIntegration(root, _ => true, appDir);

    Console.WriteLine("Word / Excel sidebar:");
    Check("add-in found next to the app", both.AddinAvailable, both.AddinDll);
    Check("nothing registered at first", States(both) == "Word=NotRegistered,Excel=NotRegistered", States(both));
    Check("first run: the offer is shown", Bar(both) == OfficeBarKind.Offer);
    Check("after Not now: no bar", Bar(both, dismissed: true) == OfficeBarKind.None);

    both.Enable();
    Check("Enable turns it on in both", States(both) == "Word=On,Excel=On", States(both));
    Check("Enable sets LoadBehavior 3", (int)root.OpenSubKey(string.Format(Addins, "Excel"))!.GetValue("LoadBehavior")! == 3);
    string codeBase = (string)root.OpenSubKey(Inproc)!.GetValue("CodeBase")!;
    Check("class registered with this copy of the DLL", codeBase == "file:///" + both.AddinDll.Replace('\\', '/'), codeBase);
    Check("32-bit Office registration written too", root.OpenSubKey(Inproc.Replace(@"Classes\CLSID", @"Classes\Wow6432Node\CLSID")) is not null);
    Check("host folder recorded for the sidebar", (string?)root.OpenSubKey(@"Software\Cloakwing")!.GetValue("InstallDir") == appDir);
    Check("on: no bar", Bar(both) == OfficeBarKind.None);

    // Office switches a slow add-in off by resetting LoadBehavior.
    using (var k = root.OpenSubKey(string.Format(Addins, "Excel"), true)!) k.SetValue("LoadBehavior", 2, RegistryValueKind.DWord);
    Check("switched off by Excel is noticed", States(both) == "Word=On,Excel=DisabledByOffice", States(both));
    Check("Re-enable bar shows, even after Not now", Bar(both, dismissed: true) == OfficeBarKind.Reenable);
    both.Enable();
    Check("Re-enable turns it back on", States(both) == "Word=On,Excel=On", States(both));

    // Office hard-disables a crashing add-in by listing it; another vendor's entry sits beside ours.
    string disabled = @"Software\Microsoft\Office\16.0\Word\Resiliency\DisabledItems";
    using (var k = root.CreateSubKey(disabled))
    {
        k.SetValue("A1B2", Encoding.Unicode.GetBytes("\u0001\0\0\0" + both.AddinDll.ToLowerInvariant() + "\0secure automation\0"), RegistryValueKind.Binary);
        k.SetValue("C3D4", Encoding.Unicode.GetBytes(@"c:\program files\other\otheraddin.dll" + "\0"), RegistryValueKind.Binary);
    }
    Check("the disabled list in Word is noticed", States(both) == "Word=DisabledByOffice,Excel=On", States(both));
    both.Enable();
    var left = root.OpenSubKey(disabled)!.GetValueNames();
    Check("Enable clears our entry only", States(both) == "Word=On,Excel=On" && left.Length == 1 && left[0] == "C3D4", string.Join(",", left));

    both.Disable();
    Check("Disable switches it off, stays registered", States(both) == "Word=Off,Excel=Off", States(both));
    Check("off by choice is not blamed on Office", Bar(both, dismissed: true) == OfficeBarKind.None);
    both.Enable();

    using (var k = root.OpenSubKey(Inproc, true)!) k.SetValue("CodeBase", "file:///C:/Old Copy/out/app/Cloakwing.OfficeAddIn.dll");
    Check("the sidebar of another copy is noticed", States(both) == "Word=OtherCopy,Excel=OtherCopy", States(both));
    Check("Use this version bar shows", Bar(both) == OfficeBarKind.OtherCopy);
    both.Enable();
    Check("Enable points Office at this copy", States(both) == "Word=On,Excel=On", States(both));

    root.DeleteSubKeyTree("Software", false);
    var wordOnly = new OfficeIntegration(root, app => app == "Word", appDir);
    wordOnly.Enable();
    Check("only installed apps are touched", root.OpenSubKey(string.Format(Addins, "Excel")) is null && States(wordOnly) == "Word=On,Excel=absent", States(wordOnly));

    root.DeleteSubKeyTree("Software", false);
    Check("no Office: no bar", Bar(new OfficeIntegration(root, _ => false, appDir)) == OfficeBarKind.None);
    var noAddin = new OfficeIntegration(root, _ => true, Path.GetTempPath());
    bool threw = false;
    try { noAddin.Enable(); } catch (FileNotFoundException) { threw = true; }
    Check("add-in files missing: no bar, Enable refuses", Bar(noAddin) == OfficeBarKind.None && threw);

    Console.WriteLine("File Explorer:");
    string exe = Path.Combine(appDir, "Cloakwing.exe");
    string oldVerb = @"Software\Classes\SystemFileAssociations\.docx\shell\Cloakwing\command";
    root.CreateSubKey(oldVerb).Dispose();
    Check("not registered at first", !ShellIntegration.IsRegistered(root));
    ShellIntegration.Register(root, exe, sendTo);
    Check("registered for every file type", ShellIntegration.IsRegistered(root));
    string? cmd = (string?)root.OpenSubKey(@"Software\Classes\SystemFileAssociations\.xlsx\shell\SAReview\command")!.GetValue("");
    Check("right-click command opens the review", cmd == $"\"{exe}\" review \"%1\"", cmd ?? "");
    Check("menu entry of the previous version removed", root.OpenSubKey(oldVerb) is null);
    Check("listed under Open with", root.OpenSubKey(@"Software\Classes\.csv\OpenWithProgids")!.GetValueNames().Contains("Cloakwing.Document"));
    Check("default app for the type is left alone", root.OpenSubKey(@"Software\Classes\.docx")!.GetValue("") is null);
    Check("Open with shows the product name", (string?)root.OpenSubKey(@"Software\Classes\Applications\Cloakwing.exe")!.GetValue("FriendlyAppName") == "Cloakwing");
    Check("Send To shortcut created", File.Exists(Path.Combine(sendTo, ShellIntegration.SendToName)));
    ShellIntegration.Unregister(root, sendTo);
    Check("Unregister removes all of it", !ShellIntegration.IsRegistered(root)
          && root.OpenSubKey(@"Software\Classes\Cloakwing.Document") is null
          && !root.OpenSubKey(@"Software\Classes\.csv\OpenWithProgids")!.GetValueNames().Contains("Cloakwing.Document")
          && !File.Exists(Path.Combine(sendTo, ShellIntegration.SendToName)));

    Console.WriteLine("Opening documents in Word / Excel (no loop back into this app):");
    string self = Path.Combine(appDir, "Cloakwing.exe");
    string fakeOffice = Path.Combine(Path.GetTempPath(), "sa-fake-office-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(fakeOffice);
    string word = Path.Combine(fakeOffice, "WINWORD.EXE");
    File.WriteAllText(word, "");
    try
    {
        Check("Word found through App Paths", OfficeLauncher.Resolve("Word", n => n == "WINWORD.EXE" ? word : null, _ => null, self) == word);
        Check("Word found through its document class", OfficeLauncher.Resolve("Word", _ => null, _ => "\"" + word + "\" /n \"%1\"", self) == word);
        Check("this app is never used as Word", OfficeLauncher.Resolve("Word", _ => self, _ => "\"" + self + "\" review \"%1\"", self) is null);
        Check("a program not named WINWORD.EXE is refused", OfficeLauncher.Resolve("Word", _ => @"C:\Windows\notepad.exe", _ => null, self) is null);
        Check("Excel is not opened as Word", OfficeLauncher.Resolve("Excel", _ => word, _ => null, self) is null);
        Check("command line parsed without quotes", OfficeLauncher.ExeFromCommand(@"C:\Office\WINWORD.EXE /n %1") == @"C:\Office\WINWORD.EXE");
        var t0 = DateTime.UtcNow;
        Check("first request goes through", !OfficeLauncher.SentRecently(@"C:\docs\a.docx", t0));
        Check("a repeat within seconds is ignored", OfficeLauncher.SentRecently(@"C:\docs\a.docx", t0.AddSeconds(3)));
        Check("a later request goes through", !OfficeLauncher.SentRecently(@"C:\docs\a.docx", t0.AddSeconds(30)));
    }
    finally { Directory.Delete(fakeOffice, true); }

    Console.WriteLine("Installer steps:");
    root.DeleteSubKeyTree("Software", false);
    root.DeleteSubKeyTree("Environment", false);
    using (var env = root.CreateSubKey("Environment")) env.SetValue("Path", @"%USERPROFILE%\tools;C:\Other Thing\bin", RegistryValueKind.ExpandString);
    InstallIntegration.Install(root, appDir, _ => true, touchProfile: false);
    var installed = new OfficeIntegration(root, _ => true, appDir);
    Check("sidebar registered but switched off", States(installed) == "Word=Off,Excel=Off", States(installed));
    Check("so the app offers it on first run", Bar(installed) == OfficeBarKind.Offer);
    Check("Explorer entries added", ShellIntegration.IsRegistered(root));
    string? runValue = (string?)root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")!.GetValue("CloakwingHost");
    Check("host starts at sign-in", runValue == "\"" + Path.Combine(appDir, "Sa.Host.exe") + "\"" && InstallIntegration.HostStartsAtSignIn(root), runValue ?? "");
    string pathNow = (string)root.OpenSubKey("Environment")!.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
    Check("bin folder appended to PATH, the rest untouched", pathNow == @"%USERPROFILE%\tools;C:\Other Thing\bin;" + Path.Combine(appDir, "bin"), pathNow);
    Check("PATH stays an expandable value", root.OpenSubKey("Environment")!.GetValueKind("Path") == RegistryValueKind.ExpandString);

    installed.Enable();                                             // the user turns the sidebar on...
    InstallIntegration.Install(root, appDir, _ => true, touchProfile: false);   // ...then installs an update
    Check("an update keeps the sidebar on", States(installed) == "Word=On,Excel=On", States(installed));
    pathNow = (string)root.OpenSubKey("Environment")!.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
    Check("an update does not add PATH twice", pathNow.Split(';').Count(p => p.EndsWith(@"\bin") && p.StartsWith(appDir)) == 1, pathNow);

    InstallIntegration.Uninstall(root, appDir, deleteData: false, touchProfile: false);
    Check("uninstall removes the sidebar registration", States(installed) == "Word=NotRegistered,Excel=NotRegistered"
          && root.OpenSubKey(Inproc) is null && root.OpenSubKey(string.Format(Addins, "Word")) is null, States(installed));
    Check("uninstall removes the Explorer entries", !ShellIntegration.IsRegistered(root));
    Check("uninstall removes the sign-in start", !InstallIntegration.HostStartsAtSignIn(root));
    pathNow = (string)root.OpenSubKey("Environment")!.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
    Check("uninstall restores PATH exactly", pathNow == @"%USERPROFILE%\tools;C:\Other Thing\bin", pathNow);

    Console.WriteLine("Upgrading a copy installed as Secure Automation:");
    root.DeleteSubKeyTree("Software", false);
    string oldBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SecureAutomation", "bin");
    using (var env = root.CreateSubKey("Environment")) env.SetValue("Path", @"C:\Other Thing\bin;" + oldBin, RegistryValueKind.ExpandString);
    foreach (string app in new[] { "Word", "Excel" })
        using (var k = root.CreateSubKey($@"Software\Microsoft\Office\{app}\Addins\SecureAutomation.OfficeAddIn")) k.SetValue("LoadBehavior", 3, RegistryValueKind.DWord);
    root.CreateSubKey(@"Software\Classes\SecureAutomation.OfficeAddIn\CLSID").Dispose();
    root.CreateSubKey(@"Software\Classes\SecureAutomation.Document").Dispose();
    using (var k = root.CreateSubKey(@"Software\Classes\.docx\OpenWithProgids")) k.SetValue("SecureAutomation.Document", Array.Empty<byte>(), RegistryValueKind.None);
    root.CreateSubKey(@"Software\Classes\Applications\SecureAutomation.App.exe").Dispose();
    using (var k = root.CreateSubKey(@"Software\SecureAutomation")) k.SetValue("InstallDir", @"C:\gone");
    using (var k = root.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) k.SetValue("SecureAutomationHost", @"C:\gone\Sa.Host.exe");
    InstallIntegration.Install(root, appDir, _ => true, touchProfile: false);
    Check("old sidebar entries removed", root.OpenSubKey(@"Software\Microsoft\Office\Word\Addins\SecureAutomation.OfficeAddIn") is null
          && root.OpenSubKey(@"Software\Classes\SecureAutomation.OfficeAddIn") is null);
    Check("the sidebar stays on after the rename", States(installed) == "Word=On,Excel=On", States(installed));
    Check("old Explorer entries removed", root.OpenSubKey(@"Software\Classes\SecureAutomation.Document") is null
          && root.OpenSubKey(@"Software\Classes\Applications\SecureAutomation.App.exe") is null
          && !root.OpenSubKey(@"Software\Classes\.docx\OpenWithProgids")!.GetValueNames().Contains("SecureAutomation.Document"));
    Check("old settings key and sign-in start removed", root.OpenSubKey(@"Software\SecureAutomation") is null
          && root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")!.GetValue("SecureAutomationHost") is null);
    pathNow = (string)root.OpenSubKey("Environment")!.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)!;
    Check("old bin folder taken off PATH", pathNow == @"C:\Other Thing\bin;" + Path.Combine(appDir, "bin"), pathNow);
    InstallIntegration.Uninstall(root, appDir, deleteData: false, touchProfile: false);
}
finally
{
    root.Dispose();
    Registry.CurrentUser.DeleteSubKeyTree(sandboxPath, false);
    using (var hive = Registry.CurrentUser.OpenSubKey(@"Software\Cloakwing\TestHive", true))
        if (hive is { SubKeyCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\Cloakwing\TestHive", false);
    if (Directory.Exists(sendTo)) Directory.Delete(sendTo, true);
}
Console.WriteLine(failed == 0 ? "INTEGRATION PASS" : $"INTEGRATION FAIL ({failed})");
return failed == 0 ? 0 : 1;
