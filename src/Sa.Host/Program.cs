using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Cloakwing;
using Cloakwing.Audit;
using Cloakwing.Client;
using Cloakwing.Decision;
using Cloakwing.Detection.Nlp;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Masking;
using Cloakwing.Model;
using Cloakwing.Service;

// ------------------------------------------------------------------------------------------------
// Cloakwing local service.
// - Named pipe:  \\.\pipe\Cloakwing-{user SID}   (current user only)
// JSON-RPC 2.0, 4-byte length prefix. There is no HTTP or TCP listener (build spec D4).
// ------------------------------------------------------------------------------------------------

// Single-instance guard: if another instance is already serving, exit quietly so the UI can
// safely auto-spawn the service on launch. The mutex stays alive for the process lifetime
// (the service runs until stopped).
var mutex = new Mutex(true, @"Local\Cloakwing.Host" + PipeNames.InstanceSuffix, out bool createdNew);
if (!createdNew)
{
    Console.WriteLine("[service] already running; exiting.");
    return;
}

// --exit-with <pid>: stop when that process ends. The MCP server of a Claude plugin passes its
// own id, so closing Claude leaves no engine running in the background.
int exitWith = Array.IndexOf(args, "--exit-with") is int at and >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out int owner) ? owner : 0;
if (exitWith > 0)
{
    _ = Task.Run(async () =>
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(exitWith); await p.WaitForExitAsync(); }
        catch (ArgumentException) { /* already gone */ }
        Environment.Exit(0);
    });
}

OfficeFormats.Register();   // Word and Excel support (Sa.Documents)

// Everything the host keeps lives in one per-user folder. SA_DATA_DIR redirects it (tests).
var dataDir = UserDataFolder.Resolve();
Directory.CreateDirectory(dataDir);

// Installed copies keep AI assistants and other tools out of the vault: restore requests are
// served only to the app and to Word/Excel, and the data folder tells AI tools not to open it.
bool vaultGuard = VaultGuard.Enforced(AppContext.BaseDirectory);
if (vaultGuard) VaultGuard.WriteNotices(dataDir);

var packs = LoadPacks(args);
var policy = LoadPolicy();
policy.Fingerprint = RulePackLoader.Fingerprint(packs);
var vault = CreateVault(dataDir);

// Audit trail: always on disk, append-only and hash-chained (audit.jsonl).
IAuditLog audit = new JsonlAuditLog(Path.Combine(dataDir, "audit.jsonl"));

// Adaptive decision layer: retrains itself in-process from user feedback (persisted per user).
var decision = new AdaptiveDecisionModel(retrainThreshold: 20, persistDir: dataDir);

// Optional BERT NER (recall safety net).
BertNerDetector? ner = null;
if (File.Exists(AssetPaths.BertNerInt8Onnx) && File.Exists(AssetPaths.BertNerVocab) && File.Exists(AssetPaths.BertNerLabels))
    ner = new BertNerDetector(AssetPaths.BertNerInt8Onnx, AssetPaths.BertNerVocab, AssetPaths.BertNerLabels);

// Remembered group decisions (format + header/context), encrypted for this Windows user.
var learned = new LearnedPatterns(dataDir,
    b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
    b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
var engine = new MaskingEngine(packs, policy, vault, audit, ner, decision, logger: null, learned: learned);
Console.WriteLine($"[service] NER: {(ner is null ? "disabled" : "enabled")}  audit: {audit.Count} entries on disk");

// The free allowance (1,000,000 tokens) and the $5/month licence apply to installed and
// packaged copies (plan.dat in the data folder, encrypted for this user). The online check sends
// only the licence key, at most about once a day, and only when a key was entered.
Cloakwing.Licensing.LicenceManager? licence = vaultGuard || Environment.GetEnvironmentVariable("SA_ENFORCE_PLAN") == "1"
    ? new Cloakwing.Licensing.LicenceManager(dataDir,
        b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
        b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
        check: Cloakwing.Licensing.LicenceService.Checker())
    : null;
licence?.CheckSoon();

var dispatcher = new JsonRpcDispatcher(engine, policy, new ServiceInfo
{
    NerEnabled = ner is not null,
    RulePacks = packs.Select(p => $"{(p.Name.Length > 0 ? p.Name : p.PackId)} {p.PackVersion}".Trim()).ToList(),
    Audit = audit,
    DataFolder = dataDir,
    AuditMode = "Hash-chained, on disk (audit.jsonl)",
    Version = typeof(JsonRpcDispatcher).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
    ModelVersion = ner is null ? null : FileHash(AssetPaths.BertNerInt8Onnx),
    RulePackHash = policy.Fingerprint ?? "",
    VaultBacked = true,
    VaultCallerAllowed = vaultGuard ? caller => VaultGuard.CallerAllowed(caller, AppContext.BaseDirectory) : null,
    VaultRefusal = VaultGuard.Refusal,
    Licence = licence,
    Redactor = null,   // PDF / image redaction is not part of this build (see IFileRedactor)
    VerifyAudit = () =>
    {
        var v = JsonlAuditLog.VerifyFile(Path.Combine(dataDir, "audit.jsonl"));
        return (v.Ok, v.Entries, v.Message);
    },
});

// One transport only: a named pipe that only the signed-in user can open. No TCP listener.
Console.WriteLine($"[service] ready on pipe {PipeNames.Current}. press Ctrl+C to stop.");
await NamedPipeLoop(dispatcher);
GC.KeepAlive(mutex);

// ------------------------------------------------------------------------------------------------

static async Task NamedPipeLoop(JsonRpcDispatcher dispatcher)
{
    string pipeName = PipeNames.Current;
    while (true)
    {
        // The handler task owns (and disposes) the connection; the loop immediately opens a fresh
        // instance for the next caller. CurrentUserOnly restricts the pipe to the same user.
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await server.WaitForConnectionAsync(); }
        catch (IOException) { server.Dispose(); continue; }
        _ = Task.Run(async () =>
        {
            using var _conn = server;
            try
            {
                var lengthBuf = new byte[4];
                await server.ReadExactlyAsync(lengthBuf);
                int len = BitConverter.ToInt32(lengthBuf);
                if (len <= 0 || len > PipeNames.MaxMessageBytes) return;   // refuse absurd lengths
                var buf = new byte[len];
                await server.ReadExactlyAsync(buf);
                var request = JsonNode.Parse(Encoding.UTF8.GetString(buf));
                var response = dispatcher.Handle(request!, ClientProgram(server));
                var payload = Encoding.UTF8.GetBytes(response.ToJsonString());
                await server.WriteAsync(BitConverter.GetBytes(payload.Length));
                await server.WriteAsync(payload);
                await server.FlushAsync();
            }
            catch { /* connection dropped */ }
        });
    }
}

// The program on the other end of the pipe (full path), or null when it cannot be read.
static string? ClientProgram(NamedPipeServerStream pipe)
{
    try
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)) return null;
        using var process = System.Diagnostics.Process.GetProcessById((int)pid);
        return process.MainModule?.FileName;
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
    {
        return null;
    }
}

[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint clientProcessId);

static string FileHash(string path)
{
    using var fs = File.OpenRead(path);
    return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
}

static IReadOnlyList<RulePack> LoadPacks(string[] args)
{
    var loader = new RulePackLoader();
    var packs = new List<RulePack>();
    // Rule packs are bundled next to the executable (or under LocalState for admin imports).
    var dir = Path.Combine(AppContext.BaseDirectory, "rules");
    if (!Directory.Exists(dir)) dir = AppContext.BaseDirectory;
    foreach (var f in Directory.EnumerateFiles(dir, "*.yaml"))
        packs.Add(loader.Load(f));
    foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        packs.Add(loader.Load(f));
    return packs;
}

static Policy LoadPolicy()
{
    // In production, policies are loaded from signed config with admin-lock enforcement.
    return new Policy { Name = "default-hipaa", Version = "1.0.0", AutoApproveRules = true };
}

static IVault CreateVault(string appDir)
{
    var protector = new DpapiKeyProtector(appDir);
    return new SqlCipherVault(Path.Combine(appDir, "vault.db"), protector.GetOrCreateKey());
}
