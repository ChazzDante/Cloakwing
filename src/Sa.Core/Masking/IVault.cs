namespace Cloakwing.Masking;

/// <summary>
/// The encrypted mapping store. Scoped per user + per project. Same original value maps to the same
/// placeholder within a session (and across a project when a ProjectId is set).
/// </summary>
public interface IVault : IDisposable
{
    string CreateSession(string policyName, string? projectId, int expiryDays, string? fingerprint);
    Session? GetSession(string sessionId);

    /// <summary>Existing placeholder for a value in a session, or null if not yet masked.</summary>
    string? LookupPlaceholder(string sessionId, string value, string entityType);

    /// <summary>Persist value → placeholder. Returns false on collision (caller retries).</summary>
    bool StoreMapping(string sessionId, string value, string entityType, string placeholder);

    /// <summary>Every mapping stored for a session (loaded once per masking run).</summary>
    IReadOnlyList<VaultMapping> ListMappings(string sessionId);

    /// <summary>Group the writes that follow into one transaction; committed when disposed.</summary>
    IDisposable BeginBatch();

    /// <summary>Reverse lookup for rehydration: placeholder → original.</summary>
    string? LookupOriginal(string sessionId, string placeholder);

    /// <summary>
    /// Sessions that know any of these placeholders, with how many of them each knows (expired
    /// sessions left out). Used to find which session a masked text or file came from.
    /// </summary>
    IReadOnlyList<SessionMatch> MatchSessions(IReadOnlyCollection<string> placeholders);
}

public sealed record VaultMapping(string Value, string EntityType, string Placeholder);

public sealed record SessionMatch(string SessionId, int Known, DateTimeOffset CreatedUtc);

public sealed class Session
{
    public string Id { get; set; } = "";
    public string PolicyName { get; set; } = "";
    public string? ProjectId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
    public string? Fingerprint { get; set; }
}
