namespace Cloakwing;

/// <summary>
/// The per-user folder that holds the vault, its key, the audit log and the app's settings:
/// %LOCALAPPDATA%\Cloakwing. SA_DATA_DIR redirects it (tests).
///
/// Before the rename the folder was %LOCALAPPDATA%\SecureAutomation. The first program to start
/// after an upgrade moves it across, so existing sessions can still be restored. If the move fails
/// (an old engine still has the vault open), the old folder keeps being used until the next start.
/// The Claude plugin (a package marked with vault-guard.on, not installed by the MSI) leaves the
/// folder alone while Secure Automation itself is still installed, and starts a folder of its own:
/// moving it would take the vault away from the old app, which the plugin does not replace.
/// </summary>
public static class UserDataFolder
{
    public const string Name = "Cloakwing";
    public const string LegacyName = "SecureAutomation";

    public static string LocalRoot => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Resolve()
    {
        if (Environment.GetEnvironmentVariable("SA_DATA_DIR") is { Length: > 0 } custom) return custom;
        string current = Path.Combine(LocalRoot, Name);
        string legacy = Path.Combine(LocalRoot, LegacyName);
        if (Directory.Exists(current) || !Directory.Exists(legacy)) return current;
        if (IsPackage() && LegacyAppInstalled()) return current;
        try
        {
            Directory.Move(legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return Directory.Exists(current) ? current : legacy;
        }
    }

    private static bool IsPackage() => File.Exists(Path.Combine(AppContext.BaseDirectory, "vault-guard.on"));

    /// <summary>Is Secure Automation still installed for this user (its engine still on disk)?</summary>
    public static bool LegacyAppInstalled() =>
        File.Exists(Path.Combine(LocalRoot, "Programs", LegacyName, "Sa.Host.exe"));
}
