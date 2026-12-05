using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Cloakwing.App;

/// <summary>
/// Switches between the bright and dark themes at runtime by swapping the colour dictionary
/// (Themes/Light.xaml or Themes/Dark.xaml). "system" follows the Windows app-mode setting.
/// </summary>
internal static class ThemeManager
{
    /// <summary>Raised after the colours change, for views that paint with resolved brushes.</summary>
    public static event Action? Changed;

    public static bool IsDark { get; private set; }

    public static void Apply(string preference)
    {
        bool dark = preference switch
        {
            "dark" => true,
            "light" => false,
            _ => SystemPrefersDark(),
        };
        IsDark = dark;

        var colours = new ResourceDictionary
        {
            Source = new Uri($"/Cloakwing;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative),
        };
        var merged = Application.Current.Resources.MergedDictionaries;
        // Slot 0 is always the colour dictionary (see App.xaml); Styles.xaml follows it.
        merged[0] = colours;

        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
        Changed?.Invoke();
    }

    /// <summary>Flip between bright and dark and remember the choice.</summary>
    public static void Toggle()
    {
        var settings = AppSettings.Current;
        settings.Theme = IsDark ? "light" : "dark";
        settings.Save();
        Apply(settings.Theme);
    }

    /// <summary>Tell Windows which frame colour to draw (window border / shadow on Windows 11).</summary>
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
    }

    private static bool SystemPrefersDark()
    {
        try
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            return Registry.GetValue(key, "AppsUseLightTheme", 1) is int v && v == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
