using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using Cloakwing.Client;

namespace Cloakwing.App;

/// <summary>
/// Auto-starts the local engine service (idempotent — the service exits if already running) and
/// returns a connected client. If a service from an older build is still running it is replaced,
/// because the review UI needs methods the older service does not have.
/// </summary>
internal static class ServiceManager
{
    /// <summary>Lowest service API level this UI can work with (see JsonRpcDispatcher.ApiVersion).</summary>
    private const int RequiredApiVersion = 6;

    private static string ServiceExe => Path.Combine(AppContext.BaseDirectory, "Sa.Host.exe");

    public static bool Connected { get; private set; }

    public static async Task<LocalServiceClient> ConnectAsync()
    {
        var client = new LocalServiceClient();
        Spawn();

        bool replacedOld = false;
        for (int i = 0; i < 40; i++)
        {
            try
            {
                var info = await client.CallAsync("get_info");
                if ((info["api_version"]?.GetValue<int>() ?? 0) >= RequiredApiVersion)
                {
                    Connected = true;
                    return client;
                }
                if (!replacedOld) { ReplaceOldService(); replacedOld = true; }
            }
            catch (InvalidOperationException) when (!replacedOld)
            {
                // The service answered but does not know get_info: it is an older build.
                ReplaceOldService();
                replacedOld = true;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException)
            {
                // Not up yet (or still starting) — retry.
            }
            await Task.Delay(300);
        }

        Connected = false;
        return client; // service unavailable — the UI shows a "not connected" message on first use
    }

    private static void Spawn()
    {
        if (!File.Exists(ServiceExe)) return;
        try
        {
            Process.Start(new ProcessStartInfo(ServiceExe) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Could not start it; ConnectAsync reports the disconnected state.
        }
    }

    private static void ReplaceOldService()
    {
        foreach (var p in Process.GetProcessesByName("Sa.Host"))
        {
            try { p.Kill(); p.WaitForExit(3000); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            finally { p.Dispose(); }
        }
        Spawn();
    }

    /// <summary>Calls the service and converts failures into a message fit to show the user.</summary>
    public static async Task<(JsonObject? Result, string? Error)> TryCallAsync(LocalServiceClient client, string method, JsonObject? parameters = null)
    {
        try
        {
            return (await client.CallAsync(method, parameters), null);
        }
        catch (InvalidOperationException ex)
        {
            // JSON-RPC error from the service, formatted "code: message".
            int colon = ex.Message.IndexOf(": ", StringComparison.Ordinal);
            return (null, colon > 0 ? ex.Message[(colon + 2)..] : ex.Message);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return (null, "The local masking service is not responding. Close and reopen Cloakwing to restart it.");
        }
    }
}
