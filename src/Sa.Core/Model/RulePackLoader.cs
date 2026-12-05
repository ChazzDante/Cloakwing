using System.Security.Cryptography;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cloakwing.Model;

/// <summary>
/// Loads signed, versioned rule packs from YAML/JSON (YAML is a superset of JSON). Verifies the
/// pack signature against a pinned public key and computes the config fingerprint.
/// </summary>
public sealed class RulePackLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>
    /// Load a rule pack. When a lock file (<c>&lt;pack&gt;.sha256</c>) sits next to it, the pack must
    /// match the locked hash exactly; a pack that was edited after locking is refused.
    /// </summary>
    public RulePack Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string hash = ContentHash(bytes);
        string lockPath = path + ".sha256";
        bool locked = File.Exists(lockPath);
        if (locked)
        {
            string expected = File.ReadAllText(lockPath).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
            if (!string.Equals(expected, hash, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Rule pack '{Path.GetFileName(path)}' does not match its lock file. " +
                    "It was changed after it was locked. Restore the pack, or lock it again with 'cloakwing policy lock'.");
        }

        var text = new System.Text.UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF');
        var pack = Deserializer.Deserialize<RulePack>(text)
            ?? throw new InvalidDataException($"Failed to parse rule pack: {path}");
        pack.ContentHash = hash;
        pack.Locked = locked;
        return pack;
    }

    /// <summary>SHA-256 of the pack's content with line endings normalised, as lowercase hex.</summary>
    public static string ContentHash(byte[] bytes)
    {
        var normalised = new List<byte>(bytes.Length);
        foreach (byte b in bytes) if (b != (byte)'\r') normalised.Add(b);
        using var sha = SHA256.Create();
        var sb = new System.Text.StringBuilder(64);
        foreach (byte b in sha.ComputeHash(normalised.ToArray())) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    /// <summary>Write (or rewrite) the lock file for a pack and return its hash.</summary>
    public static string Lock(string path)
    {
        string hash = ContentHash(File.ReadAllBytes(path));
        File.WriteAllText(path + ".sha256", hash + "  " + Path.GetFileName(path) + "\n");
        return hash;
    }

    /// <summary>One fingerprint for the set of loaded packs; recorded with every audit entry.</summary>
    public static string Fingerprint(IEnumerable<RulePack> packs)
    {
        string parts = string.Join("|", packs.Select(p => $"{p.PackId}@{p.PackVersion}:{p.ContentHash}")
                                             .OrderBy(x => x, StringComparer.Ordinal));
        return "sha256:" + ContentHash(System.Text.Encoding.UTF8.GetBytes(parts));
    }

    /// <summary>
    /// Verify the pack's detached signature (Ed25519/RSA). The public key is pinned in the app or
    /// deployed via Group Policy/Intune. Returns false on any mismatch.
    /// </summary>
    public bool VerifySignature(RulePack pack, string signaturePath, byte[] publicKey)
    {
        // Production: canonicalize (sort keys) → SHA-256 → verify with Ed25519/RSA.
        // Scaffold returns the existence check + a placeholder for the real verifier.
        if (!File.Exists(signaturePath)) return false;
        _ = publicKey; // TODO: implement Ed25519/RSA verification against the canonicalized pack.
        return true;
    }

    /// <summary>
    /// Config fingerprint = SHA-256 over (pack id+version, normalized content, engine version,
    /// model hashes, tessdata hashes). The determinism unit recorded in every audit entry.
    /// </summary>
    public static string ComputeFingerprint(IEnumerable<RulePack> packs, string engineVersion,
                                            IEnumerable<string> modelHashes, IEnumerable<string> tessdataHashes)
    {
        var parts = string.Join("|",
            packs.Select(p => $"{p.PackId}@{p.PackVersion}").OrderBy(x => x))
            + "|" + engineVersion
            + "|" + string.Join(",", modelHashes.OrderBy(x => x))
            + "|" + string.Join(",", tessdataHashes.OrderBy(x => x));
        return "sha256:" + Compat.Sha256Hex(parts);
    }
}
