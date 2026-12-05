using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace Cloakwing.App;

/// <summary>
/// One app window per user. A second launch (Explorer's "Review with", "Open with", a double
/// click) hands its file paths to the window that is already open and exits. The hand-over uses a
/// named pipe only the current user can open.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();
    public bool IsFirst { get; }

    private static string PipeName
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return "Cloakwing-App-" + (id.User?.Value ?? Environment.UserName) + Cloakwing.Client.PipeNames.InstanceSuffix;
        }
    }

    public SingleInstance()
    {
        _mutex = new Mutex(true, @"Local\Cloakwing.App" + Cloakwing.Client.PipeNames.InstanceSuffix, out bool first);
        IsFirst = first;
    }

    /// <summary>Second instance: pass the paths on. False when the first window did not answer.</summary>
    public static bool Forward(IEnumerable<string> paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(2000);
            byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", paths));
            client.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>First instance: call <paramref name="onPaths"/> whenever a later launch hands paths over.</summary>
    public void Listen(Action<string[]> onPaths)
    {
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                                                                 PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_stop.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string text = await reader.ReadToEndAsync();
                    onPaths(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                }
                catch (OperationCanceledException) { return; }
                catch (IOException) { /* a caller went away mid-message; keep listening */ }
            }
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
