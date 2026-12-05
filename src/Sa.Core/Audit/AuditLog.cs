using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cloakwing.Audit;

/// <summary>An append-only audit record. Immutable once written.</summary>
public sealed record AuditEntry
{
    public required string User { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string Action { get; init; }        // detect | approve | reject | mask | redact | rehydrate | export
    public string? SessionId { get; init; }
    public string? InputHash { get; init; }             // SHA-256 of input file/text
    public string? OutputHash { get; init; }
    public string? PolicyVersion { get; init; }
    public string? ConfigFingerprint { get; init; }
    public string? ModelVersion { get; init; }
    public string? TessdataVersion { get; init; }
    public string? DetectionsJson { get; init; }        // detections incl. source layer + OCR confidence
    public string? RedactionVerified { get; init; }     // "true" | "false" | null
    public string? Detail { get; init; }

    public string SerializeForHash() => JsonSerializer.Serialize(this);
}

/// <summary>
/// Append-only, hash-chained audit log. Each entry's <see cref="Entry.Hash"/> commits to the previous
/// entry, making tampering evident. Verification recomputes the whole chain. This is the optional
/// "regulated mode" audit trail for validated GxP/HIPAA deployments.
/// </summary>
public sealed record Entry(AuditEntry Data, string Hash);

/// <summary>
/// Lightweight activity log — the default. A simple append-only record of who did what and when,
/// without hash-chaining or tamper-evidence. Suitable because this is a document-preparation
/// utility, not a system that authors regulated electronic records; 21 CFR Part 11 audit-trail
/// requirements do not attach by default. Swap in <see cref="HashChainAuditLog"/> for regulated
/// deployments.
/// </summary>
public sealed class ActivityLog : IAuditLog
{
    private readonly List<AuditEntry> _entries = new();
    private readonly object _lock = new();

    public IReadOnlyList<AuditEntry> Entries { get { lock (_lock) return _entries.ToArray(); } }

    public string Append(AuditEntry data)
    {
        lock (_lock)
        {
            _entries.Add(data);
            return data.TimestampUtc.UtcTicks.ToString();
        }
    }

    public bool Verify() => true; // lightweight mode: no tamper-evidence

    public int Count { get { lock (_lock) return _entries.Count; } }
}

public sealed class HashChainAuditLog : IAuditLog
{
    private readonly List<Entry> _chain = new();
    private readonly object _lock = new();

    public IReadOnlyList<Entry> Chain { get { lock (_lock) return _chain.ToArray(); } }

    public string Append(AuditEntry data)
    {
        lock (_lock)
        {
            string prev = _chain.Count == 0 ? "GENESIS" : _chain[^1].Hash;
            string hash = ComputeHash(prev, data.SerializeForHash());
            _chain.Add(new Entry(data, hash));
            return hash;
        }
    }

    public bool Verify()
    {
        lock (_lock)
        {
            string prev = "GENESIS";
            foreach (var e in _chain)
            {
                if (e.Hash != ComputeHash(prev, e.Data.SerializeForHash())) return false;
                prev = e.Hash;
            }
            return true;
        }
    }

    public int Count { get { lock (_lock) return _chain.Count; } }

    /// <summary>The chain rule: sha256(previous hash + "|" + entry JSON), shared with the on-disk log.</summary>
    public static string ComputeHash(string prevHash, string payload)
    {
        return "sha256:" + Compat.Sha256Hex(prevHash + "|" + payload);
    }
}

public interface IAuditLog
{
    string Append(AuditEntry data);
    bool Verify();
    int Count { get; }
}
