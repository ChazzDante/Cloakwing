namespace Cloakwing.App;

/// <summary>The few web addresses the app opens. All in one place so a fork can point them elsewhere.</summary>
public static class Links
{
    /// <summary>Where the donate buttons go. Change this one line to use a different donation page.</summary>
    public const string Donate = "https://github.com/sponsors/ChazzDante";

    public const string Source = "https://github.com/ChazzDante/Cloakwing";
    public const string Issues = Source + "/issues";

    /// <summary>Open a page in the default browser. False if Windows could not open it.</summary>
    public static bool Open(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
