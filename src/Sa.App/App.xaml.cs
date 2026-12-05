using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Cloakwing.App;

/// <summary>
/// Command line:
///   Cloakwing.exe [review] [file]     open the app, with the file in the masking tool
///   Cloakwing.exe mask file...        write masked copies without opening the window (Send To)
///   Cloakwing.exe --register          add the File Explorer entries
///   Cloakwing.exe --unregister        remove them
///   Cloakwing.exe --install-integration | --uninstall-integration [--delete-data]
///                                                run by the installer, no window (see InstallIntegration)
///   Cloakwing.exe --snapshot out.png [--tab mask|rehydrate|policy] [--size 1280x720] [--scale 1.5]
///                                                render the window to a picture and exit (tests)
/// </summary>
public partial class App : Application
{
    private SingleInstance? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The installer's steps: no window, no settings, exit code tells the installer how it went.
        // --registry-sandbox <key> sends every registry write under that key (trial installs).
        if (e.Args.Contains("--install-integration") || e.Args.Contains("--uninstall-integration"))
        {
            Shutdown(RunInstallerStep(e.Args));
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;

        AppSettings.Load();
        ThemeManager.Apply(AppSettings.Current.Theme);

        if (e.Args.Contains("--register"))
        {
            ShellIntegration.Register();
            MessageBox.Show("Added \"Review with Cloakwing\" to the right-click menu of Word, Excel, CSV and text files, " +
                            "to their \"Open with\" list, and to \"Send to\".",
                            "Cloakwing", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        if (e.Args.Contains("--unregister"))
        {
            ShellIntegration.Unregister();
            MessageBox.Show("Removed the Cloakwing entries from File Explorer.",
                            "Cloakwing", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        int snap = Array.IndexOf(e.Args, "--snapshot");
        string? snapshotPath = snap >= 0 && snap + 1 < e.Args.Length ? e.Args[snap + 1] : null;
        string[] files = e.Args.Where(a => !a.StartsWith('-') && a != snapshotPath && File.Exists(a)).Select(Path.GetFullPath).ToArray();

        if (e.Args.Length > 0 && e.Args[0] == "mask")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            SendToMask(files);
            return;
        }

        // One window per user: a later launch hands its file over to the open window.
        if (snapshotPath is null)
        {
            _single = new SingleInstance();
            if (!_single.IsFirst && SingleInstance.Forward(files.Length > 0 ? files : new[] { "--activate" }))
            {
                Shutdown();
                return;
            }
        }

        // Start (or attach to) the host in the background; the window opens immediately and the
        // views wait on this task the first time they need the engine.
        var service = ServiceManager.ConnectAsync();

        var window = new MainWindow(service, files.FirstOrDefault());
        MainWindow = window;

        if (snapshotPath is not null)
        {
            int tab = Array.IndexOf(e.Args, "--tab");
            int size = Array.IndexOf(e.Args, "--size"), scale = Array.IndexOf(e.Args, "--scale");
            Snapshot(window, snapshotPath, tab >= 0 && tab + 1 < e.Args.Length ? e.Args[tab + 1] : "mask",
                     size >= 0 && size + 1 < e.Args.Length ? e.Args[size + 1] : null,
                     scale >= 0 && scale + 1 < e.Args.Length && double.TryParse(e.Args[scale + 1], System.Globalization.NumberStyles.Float,
                                                                             System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 1.0);
            return;
        }

        window.Show();
        if (_single is { IsFirst: true })
            _single.Listen(paths => Dispatcher.BeginInvoke(() => window.OpenFromOutside(paths)));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }

    private static int RunInstallerStep(string[] args)
    {
        string log = Path.Combine(Path.GetTempPath(), "Cloakwing-install.log");
        try
        {
            int i = Array.IndexOf(args, "--registry-sandbox");
            string sandbox = i >= 0 && i + 1 < args.Length ? args[i + 1].Trim() : "";
            if (sandbox.Length > 0) Environment.SetEnvironmentVariable("SA_REGISTRY_SANDBOX", sandbox);   // before the first registry use
            bool real = sandbox.Length == 0;
            string appDir = AppContext.BaseDirectory;

            if (args.Contains("--install-integration"))
                InstallIntegration.Install(RegistryRoots.User, appDir, RegistryRoots.IsOfficeAppInstalled, touchProfile: real);
            else
                InstallIntegration.Uninstall(RegistryRoots.User, appDir, args.Contains("--delete-data"), touchProfile: real);

            File.AppendAllText(log, $"{DateTime.Now:s} ok: {string.Join(' ', args)} ({appDir})\n");
            return 0;
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(log, $"{DateTime.Now:s} FAILED: {string.Join(' ', args)}: {ex}\n"); } catch (IOException) { }
            return 1;
        }
    }

    /// <summary>
    /// "Send to > Cloakwing - masked copy": mask each file with the default choices and put
    /// the copies in Documents\Cloakwing\Masked. The originals are not touched.
    /// </summary>
    private async void SendToMask(string[] files)
    {
        try
        {
            if (files.Length == 0)
            {
                MessageBox.Show("No file was given.", "Cloakwing", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var client = await ServiceManager.ConnectAsync();
            var done = new List<string>();
            var problems = new List<string>();
            foreach (string file in files)
            {
                var (result, error) = await ServiceManager.TryCallAsync(client, "mask.file", new JsonObject { ["path"] = file });
                if (result is null) { problems.Add(Path.GetFileName(file) + ": " + error); continue; }
                done.Add((string)result["outputPath"]!);
                if (result["warnings"] is JsonArray warnings)
                    foreach (var w in warnings) problems.Add(Path.GetFileName(file) + ": " + (string?)w);
            }

            string message = done.Count == 0
                ? "No masked copy was written."
                : $"{done.Count} masked cop{(done.Count == 1 ? "y" : "ies")} written to\n{Path.GetDirectoryName(done[0])}\n\n" +
                  "Nothing was reviewed by a person. " + Disclaimers.HumanReview;
            if (problems.Count > 0) message += "\n\n" + string.Join("\n", problems);
            MessageBox.Show(message, "Cloakwing", MessageBoxButton.OK,
                            done.Count == 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            if (done.Count > 0)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{done[0]}\"") { UseShellExecute = true });
        }
        finally
        {
            Shutdown();
        }
    }

    /// <summary>Show the window off-screen, wait for it to settle, save it as a PNG and exit.</summary>
    /// <param name="size">Window size in layout units, "1280x720" (default: the window's own).</param>
    /// <param name="scale">Render scale: 1.5 gives a 1920x1080 image of a 1280x720 window, sharp text.</param>
    private void Snapshot(MainWindow window, string path, string tab, string? size = null, double scale = 1.0)
    {
        if (size?.Split('x') is [var w, var h] && int.TryParse(w, out int width) && int.TryParse(h, out int height))
        {
            window.MinWidth = Math.Min(window.MinWidth, width);
            window.MinHeight = Math.Min(window.MinHeight, height);
            window.Width = width;
            window.Height = height;
        }
        scale = Math.Clamp(scale, 0.5, 4.0);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = 0;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Loaded += async (_, _) =>
        {
            window.SelectTab(tab);
            await Task.Delay(4000);                                  // host connected, pages filled
            var root = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale),
                                                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using (var fs = File.Create(path)) png.Save(fs);
            Shutdown();
        };
        window.Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Last-resort handler: tell the user what happened instead of closing silently.
        MessageBox.Show(MainWindow, "Something went wrong:\n\n" + e.Exception.Message, "Cloakwing",
                        MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
