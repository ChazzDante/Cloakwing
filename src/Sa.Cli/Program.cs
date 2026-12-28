using Cloakwing;
using Cloakwing.Audit;
using Cloakwing.Detection.Nlp;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Masking;
using Cloakwing.Model;

// sa - Cloakwing command line (in-process engine).
//   cloakwing scan <file> [--paste] [--values] [--no-ml]
//   cloakwing mask <file> [-o <out>] [--paste] [--style token|realistic] [--no-ml]
//   cloakwing policy show [rules-dir]      list the rule packs, their hashes and lock state
//   cloakwing policy lock [rules-dir]      write <pack>.sha256 next to each pack
//   sa text <file>                 print the text the engine reads from a file
//   cloakwing audit verify [audit.jsonl]   recompute the audit chain (default: the per-user log)
//   cloakwing ai-notices <folder>         write the "AI assistants must not open this folder" notices
// --paste treats the file's content as text pasted into the app (no file-type knowledge).
if (args.Length == 2 && args[0] == "ai-notices")
{
    Cloakwing.Client.VaultGuard.WriteNotices(args[1]);
    foreach (var notice in Cloakwing.Client.VaultGuard.NoticeFiles) Console.WriteLine("wrote  " + notice.File);
    return 0;
}
if (args.Length >= 2 && args[0] == "policy" && args[1] is "show" or "lock")
{
    string dir = args.Length > 2 ? args[2] : Path.Combine(AppContext.BaseDirectory, "rules");
    var files = Directory.EnumerateFiles(dir, "*.yaml").OrderBy(p => p, StringComparer.Ordinal).ToList();
    if (args[1] == "lock")
        foreach (var f in files) Console.WriteLine($"locked  {RulePackLoader.Lock(f)}  {Path.GetFileName(f)}");
    else
    {
        var loaded = new List<RulePack>();
        foreach (var f in files)
        {
            try
            {
                var p = new RulePackLoader().Load(f);
                loaded.Add(p);
                Console.WriteLine($"{(p.Locked ? "locked  " : "UNLOCKED")}  {p.ContentHash}  {Path.GetFileName(f)}  {p.PackId} {p.PackVersion}  ({p.Detectors.Count} detectors)");
            }
            catch (InvalidDataException ex) { Console.WriteLine($"REJECTED  {Path.GetFileName(f)}: {ex.Message}"); return 1; }
        }
        Console.WriteLine("fingerprint  " + RulePackLoader.Fingerprint(loaded));
    }
    return 0;
}
if (args.Length >= 2 && args[0] == "audit" && args[1] == "verify")
{
    string log = args.Length > 2 ? args[2] : Path.Combine(UserDataFolder.Resolve(), "audit.jsonl");
    var (ok, entries, _, message) = JsonlAuditLog.VerifyFile(log);
    Console.WriteLine($"{(ok ? "OK" : "FAILED")}  {log}: {message}");
    return ok ? 0 : 1;
}
if (args.Length >= 2 && args[0] == "text")
{
    OfficeFormats.Register();
    using var d = ReviewDocument.Open(File.ReadAllBytes(args[1]), Path.GetExtension(args[1]).ToLowerInvariant());
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    Console.Out.Write(d.FullText);
    return 0;
}
if (args.Length < 2 || args[0] is not ("scan" or "mask"))
{
    Console.Error.WriteLine("usage: cloakwing scan|mask <file> [-o out] [--paste] [--values] [--style token|realistic] [--no-ml]\n       cloakwing policy show|lock [rules-dir]\n       cloakwing audit verify [audit.jsonl]");
    return 2;
}

string command = args[0];
string? file = null, output = null, style = "token";
bool paste = false, values = false, noMl = false;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--paste": paste = true; break;
        case "--values": values = true; break;
        case "--no-ml": noMl = true; break;
        case "-o": output = args[++i]; break;
        case "--style": style = args[++i]; break;
        default: file = args[i]; break;
    }
}
if (file is null || !File.Exists(file)) { Console.Error.WriteLine("file not found: " + file); return 2; }

OfficeFormats.Register();
var loader = new RulePackLoader();
var packs = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "rules"), "*.yaml")
    .OrderBy(p => p, StringComparer.Ordinal).Select(loader.Load).ToList();
var policy = new Policy { Name = "cli", Version = "1.0.0", AutoApproveRules = true, Fingerprint = RulePackLoader.Fingerprint(packs) };

BertNerDetector? ner = null;
if (!noMl && File.Exists(AssetPaths.BertNerInt8Onnx) && File.Exists(AssetPaths.BertNerVocab) && File.Exists(AssetPaths.BertNerLabels))
    ner = new BertNerDetector(AssetPaths.BertNerInt8Onnx, AssetPaths.BertNerVocab, AssetPaths.BertNerLabels);

var engine = new MaskingEngine(packs, policy, new InMemoryVault(), new HashChainAuditLog(), ner: ner);

string ext = Path.GetExtension(file).ToLowerInvariant();
byte[] bytes = File.ReadAllBytes(file);
using var doc = paste ? ReviewDocument.FromText(TextFileCodec.Decode(bytes, out _)) : ReviewDocument.Open(bytes, ext);

var clock = System.Diagnostics.Stopwatch.StartNew();
var detections = engine.AnalyzeFull(doc);
clock.Stop();

if (command == "scan")
{
    foreach (var r in detections)
    {
        var d = r.Detection;
        string shown = values ? "  \"" + d.Value.Replace("\n", "\n") + "\"" : "";
        Console.WriteLine($"{d.Start,7}-{d.End,-7} {d.EntityType,-22} conf={d.Confidence:F2} mask={(r.MaskByDefault ? "Y" : "n")}{shown}");
    }
}

var byType = detections.GroupBy(r => r.Detection.EntityType).OrderByDescending(g => g.Count())
    .Select(g => $"{g.Key}={g.Count()}");
Console.Error.WriteLine($"{Path.GetFileName(file)}: {detections.Count} detections in {clock.ElapsedMilliseconds} ms ({(ner is null ? "rules only" : "rules + ML")})");
Console.Error.WriteLine("  " + string.Join(" ", byType));

if (command == "mask")
{
    // Installed copies: the same free allowance and licence as the app (plan.dat, shared).
    Cloakwing.Licensing.LicenceManager? plan = Cloakwing.Client.VaultGuard.Enforced(AppContext.BaseDirectory)
                                               || Environment.GetEnvironmentVariable("SA_ENFORCE_PLAN") == "1"
        ? new Cloakwing.Licensing.LicenceManager(UserDataFolder.Resolve(),
            b => System.Security.Cryptography.ProtectedData.Protect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
            b => System.Security.Cryptography.ProtectedData.Unprotect(b, null, System.Security.Cryptography.DataProtectionScope.CurrentUser),
            check: Cloakwing.Licensing.LicenceService.Checker())
        : null;
    if (plan is not null && !plan.CanUse()) { Console.Error.WriteLine(Cloakwing.Licensing.LicenceManager.LimitMessage); return 3; }
    var spans = detections.Where(r => r.MaskByDefault)
        .Select(r => new ReviewSpan(r.Detection.Start, r.Detection.End, r.Detection.EntityType));
    var result = engine.MaskReviewed(doc, spans, null, style!, Path.GetFileName(file));
    output ??= paste
        ? Path.ChangeExtension(file, null) + ".masked.txt"
        : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, Path.GetFileNameWithoutExtension(file) + ".masked" + ext);
    if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
    { Console.Error.WriteLine("The masked copy cannot overwrite the original."); return 2; }
    File.WriteAllBytes(output, result.MaskedBytes);
    plan?.Used(result.TextExtract?.Length ?? 0);
    Console.Error.WriteLine($"  masked {result.Detections.Count} span(s) -> {output}");
}
return 0;
