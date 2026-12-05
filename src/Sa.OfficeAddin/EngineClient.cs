using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Cloakwing.OfficeAddIn
{
    /// <summary>
    /// Talks to the Cloakwing host over its named pipe (the same JSON-RPC the desktop app
    /// uses) and starts the host if it is not running. If the host still cannot be reached within
    /// about three seconds, the request is answered inside Office by the rules-only fallback
    /// engine, so the sidebar always works. Nothing leaves this computer either way.
    /// </summary>
    public static class EngineClient
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        static EngineClient() { LibraryResolver.Install(); }

        /// <summary>True while requests are answered by the rules-only engine inside Office.</summary>
        public static bool UsingFallback { get; private set; }

        /// <summary>Skip the host altogether (tests; also SA_ADDIN_FORCE_LOCAL=1).</summary>
        public static bool ForceLocal { get; set; } = Environment.GetEnvironmentVariable("SA_ADDIN_FORCE_LOCAL") == "1";

        public static Dictionary<string, object> Call(string method, Dictionary<string, object> parameters)
        {
            string request = Json.Serialize(new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0", ["id"] = "1", ["method"] = method, ["params"] = parameters,
            });

            if (!ForceLocal)
            {
                // While on the fallback, look for the host again only when a new scan starts, and
                // only briefly; a document that was opened on the fallback is finished on it.
                // Restoring needs the vault, which only the host has: always ask it, never the fallback.
                bool hostOnly = method == "rehydrate_file";
                bool newScan = method == "review_open" || method == "scan.file" || method == "host.ping";
                if (!UsingFallback || newScan || hostOnly)
                {
                    string viaHost = TryHost(request, quick: UsingFallback && !hostOnly);
                    if (viaHost != null && hostOnly) return Result(viaHost);
                    if (viaHost != null) { UsingFallback = false; return Result(viaHost); }
                }
                if (hostOnly) throw new IOException("The Cloakwing engine is not running.");
            }
            else if (method == "rehydrate_file")
                throw new IOException("The Cloakwing engine is not running.");
            UsingFallback = true;
            return Result(LocalEngine.Handle(request));
        }

        private static Dictionary<string, object> Result(string responseJson)
        {
            var response = (Dictionary<string, object>)Json.DeserializeObject(responseJson);
            if (response.TryGetValue("error", out object error) && error is Dictionary<string, object> e)
                throw new InvalidOperationException(Convert.ToString(e["message"]));
            return (Dictionary<string, object>)response["result"];
        }

        /// <summary>One request over the pipe. Null when the host cannot be reached.</summary>
        private static string TryHost(string request, bool quick)
        {
            string pipe = "Cloakwing-" + System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            int attempts = quick ? 1 : 4;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut))
                    {
                        client.Connect(quick ? 150 : attempt == 0 ? 500 : 800);
                        byte[] payload = Encoding.UTF8.GetBytes(request);
                        client.Write(BitConverter.GetBytes(payload.Length), 0, 4);
                        client.Write(payload, 0, payload.Length);
                        client.Flush();
                        byte[] body = ReadExactly(client, BitConverter.ToInt32(ReadExactly(client, 4), 0));
                        return Encoding.UTF8.GetString(body);
                    }
                }
                catch (Exception ex) when (ex is TimeoutException || ex is IOException)
                {
                    if (quick) return null;
                    if (attempt == 0) StartEngine();
                    System.Threading.Thread.Sleep(250);
                }
            }
            return null;
        }

        private static byte[] ReadExactly(Stream s, int count)
        {
            var buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buffer, read, count - read);
                if (n == 0) throw new EndOfStreamException();
                read += n;
            }
            return buffer;
        }

        /// <summary>The host lives in the app folder recorded when the add-in was registered.</summary>
        private static void StartEngine()
        {
            try
            {
                string dir = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Cloakwing", "InstallDir", null) as string;
                if (dir == null) return;
                string exe = Path.Combine(dir, "Sa.Host.exe");
                if (!File.Exists(exe)) return;
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is IOException || ex is UnauthorizedAccessException)
            {
                // Could not start it: the fallback takes over.
            }
        }
    }
}
