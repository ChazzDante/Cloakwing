using System.Security.Cryptography;
using System.Text;
using Cloakwing.Audit;
using Cloakwing.Document;
using Cloakwing.Engine;
using Cloakwing.Masking;
using Cloakwing.Model;

// Sa.Conformance <corpus-dir> <golden-file> [--write]
//   Every file in the corpus is treated as pasted text. Rules only (no language model), so the
//   result depends on nothing but Sa.Core and the rule packs. Exit 0 = identical to the golden file.
if (args.Length < 2) { Console.Error.WriteLine("usage: Sa.Conformance <corpus-dir> <golden-file> [--write]"); return 2; }
string corpus = args[0], goldenPath = args[1];
bool write = args.Contains("--write");

var loader = new RulePackLoader();
var packs = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "rules"), "*.yaml")
    .OrderBy(p => p, StringComparer.Ordinal).Select(p => loader.Load(p)).ToList();
var policy = new Policy { Name = "conformance", Version = "1.0.0", AutoApproveRules = true, Fingerprint = RulePackLoader.Fingerprint(packs) };

var sb = new StringBuilder();
sb.Append("# rule packs ").Append(policy.Fingerprint).Append('\n');
foreach (string file in Directory.GetFiles(corpus).OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
{
    string text = TextFileCodec.Decode(File.ReadAllBytes(file), out _).Replace("\r\n", "\n");
    var engine = new MaskingEngine(packs, policy, new InMemoryVault(), new HashChainAuditLog());
    using var doc = ReviewDocument.FromText(text);
    var detections = engine.AnalyzeFull(doc);
    var spans = detections.Where(r => r.MaskByDefault)
        .Select(r => new ReviewSpan(r.Detection.Start, r.Detection.End, r.Detection.EntityType));
    var masked = engine.MaskReviewed(doc, spans, null, "token", Path.GetFileName(file));

    sb.Append("## ").Append(Path.GetFileName(file)).Append("  detections=").Append(detections.Count)
      .Append("  masked-text=").Append(Hash(masked.TextExtract ?? "")).Append('\n');
    foreach (var r in detections)
    {
        var d = r.Detection;
        // Values never go into the golden file, only a short hash of each.
        sb.Append(d.Start).Append('\t').Append(d.End).Append('\t').Append(d.EntityType).Append('\t')
          .Append(r.MaskByDefault ? 'Y' : 'n').Append('\t').Append(Hash(d.Value).Substring(0, 12)).Append('\n');
    }
}
string actual = sb.ToString();

string runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
if (write)
{
    File.WriteAllText(goldenPath, actual, new UTF8Encoding(false));
    Console.WriteLine($"[{runtime}] golden written: {actual.Split('\n').Length - 1} lines");
    return 0;
}
string expected = File.ReadAllText(goldenPath, Encoding.UTF8).Replace("\r\n", "\n");
if (expected == actual)
{
    Console.WriteLine($"[{runtime}] PASS: {actual.Split('\n').Length - 1} lines identical to the golden file");
    return 0;
}
var e = expected.Split('\n'); var a = actual.Split('\n');
int shown = 0;
for (int i = 0; i < Math.Max(e.Length, a.Length) && shown < 10; i++)
{
    string el = i < e.Length ? e[i] : "<none>", al = i < a.Length ? a[i] : "<none>";
    if (el == al) continue;
    Console.WriteLine($"line {i + 1}:\n  golden: {el}\n  actual: {al}");
    shown++;
}
Console.WriteLine($"[{runtime}] FAIL: differs from the golden file");
return 1;

static string Hash(string s)
{
    using var sha = SHA256.Create();
    var sb = new StringBuilder();
    foreach (byte b in sha.ComputeHash(Encoding.UTF8.GetBytes(s))) sb.Append(b.ToString("x2"));
    return sb.ToString();
}
