using System.Collections.Concurrent;

namespace Cloakwing.Masking;

/// <summary>
/// In-memory vault for tests and the Python-prototype equivalent. NOT for production — it is
/// neither encrypted nor durable. Production uses <see cref="SqlCipherVault"/>.
/// </summary>
public sealed class InMemoryVault : IVault
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<(string, string, string), string> _mappings = new();
    private readonly ConcurrentDictionary<(string, string), string> _reverse = new();
    private int _counter;

    public string CreateSession(string policyName, string? projectId, int expiryDays, string? fingerprint)
    {
        var id = "ses_" + Interlocked.Increment(ref _counter) + "_" + Guid.NewGuid().ToString("N")[..8];
        _sessions[id] = new Session
        {
            Id = id,
            PolicyName = policyName,
            ProjectId = projectId,
            CreatedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(expiryDays),
            Fingerprint = fingerprint,
        };
        return id;
    }

    public Session? GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var s) ? s : null;

    public string? LookupPlaceholder(string sessionId, string value, string entityType) =>
        _mappings.TryGetValue((sessionId, value, entityType), out var p) ? p : null;

    public bool StoreMapping(string sessionId, string value, string entityType, string placeholder)
    {
        var key = (sessionId, value, entityType);
        if (_reverse.ContainsKey((sessionId, placeholder))) return false; // collision
        _mappings[key] = placeholder;
        _reverse[(sessionId, placeholder)] = value;
        return true;
    }

    public string? LookupOriginal(string sessionId, string placeholder) =>
        _reverse.TryGetValue((sessionId, placeholder), out var v) ? v : null;

    public IReadOnlyList<VaultMapping> ListMappings(string sessionId) =>
        _mappings.Where(kv => kv.Key.Item1 == sessionId)
                 .Select(kv => new VaultMapping(kv.Key.Item2, kv.Key.Item3, kv.Value)).ToList();

    public IReadOnlyList<SessionMatch> MatchSessions(IReadOnlyCollection<string> placeholders)
    {
        var wanted = new HashSet<string>(placeholders, StringComparer.Ordinal);
        return _reverse.Keys.Where(k => wanted.Contains(k.Item2))
            .GroupBy(k => k.Item1)
            .Where(g => _sessions.TryGetValue(g.Key, out var s) && s.ExpiresUtc > DateTimeOffset.UtcNow)
            .Select(g => new SessionMatch(g.Key, g.Count(), _sessions[g.Key].CreatedUtc))
            .ToList();
    }

    public IDisposable BeginBatch() => new NoBatch();

    private sealed class NoBatch : IDisposable { public void Dispose() { } }

    public void Dispose() { }
}
