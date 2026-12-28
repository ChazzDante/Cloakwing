using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cloakwing.Licensing;

/// <summary>What a licence key says: the plan, a random licence number, and until when it is paid.</summary>
public sealed class LicencePayload
{
    public int V { get; set; } = 1;
    /// <summary>"monthly".</summary>
    public string Plan { get; set; } = "";
    /// <summary>Random licence number. No name, email or anything about documents.</summary>
    public string Lid { get; set; } = "";
    public DateTime Iss { get; set; }
    public DateTime Exp { get; set; }
}

/// <summary>
/// Licence keys: <c>CW1.&lt;payload&gt;.&lt;signature&gt;</c>, base64url, signed with ECDSA P-256
/// (SHA-256, the 64-byte r||s form Web Crypto produces, so the licence service on Cloudflare can
/// issue them). The app holds only the public key and checks the signature on this computer.
/// </summary>
public static class LicenceKey
{
    private const string Prefix = "CW1.";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The public key that checks real licence keys (P-256 x and y, base64url).</summary>
    public const string PublicKeyX = "mfdE0t5AeKXQ02_K00RIvxXjYLFymFKczqJAiB2Ad44";
    public const string PublicKeyY = "fOYuNlZ1FhjDOfbOaehfl7rO2ZCpsNFlBT73fpwF9TI";

    public static ECDsa ProductionKey() => FromXY(PublicKeyX, PublicKeyY);

    public static ECDsa FromXY(string x, string y)
    {
        var ec = ECDsa.Create();
        ec.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = B64UrlDecode(x), Y = B64UrlDecode(y) },
        });
        return ec;
    }

    /// <summary>Sign a payload (tests only; real keys come from the licence service).</summary>
    public static string Sign(LicencePayload payload, ECDsa privateKey)
    {
        string body = B64Url(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        byte[] sig = privateKey.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256);
        return Prefix + body + "." + B64Url(sig);
    }

    public static string Clean(string key) => new string(key.Where(c => !char.IsWhiteSpace(c)).ToArray());

    /// <summary>The payload of a correctly signed key, or null (wrong format, altered, or not ours).</summary>
    public static LicencePayload? Verify(string? key, ECDsa publicKey)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        key = Clean(key!);   // pasted across lines
        if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        string[] parts = key.Substring(Prefix.Length).Split('.');
        if (parts.Length != 2) return null;
        try
        {
            if (!publicKey.VerifyData(Encoding.ASCII.GetBytes(parts[0]), B64UrlDecode(parts[1]), HashAlgorithmName.SHA256)) return null;
            var p = JsonSerializer.Deserialize<LicencePayload>(B64UrlDecode(parts[0]), Json);
            return p is { V: 1 } && p.Plan == "monthly" && p.Lid.Length > 0 ? p : null;
        }
        catch (Exception ex) when (ex is FormatException || ex is JsonException || ex is CryptographicException || ex is ArgumentException) { return null; }
    }

    public static string B64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] B64UrlDecode(string s)
    {
        string b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}

/// <summary>Where the user stands.</summary>
public sealed record LicenceStatus(
    string Plan,              // "free" (allowance left), "limit" (allowance used, no licence) or "subscribed"
    bool Unlimited,
    long TokensUsed,
    long FreeTokens,
    DateTime? PaidUntilUtc,   // the licence's paid-until date (a grace period follows)
    string? LicenceNumber,
    string Message);

/// <summary>The licence service's answer to a check. Status: active, cancelled, suspended, ended or invalid.</summary>
public sealed record LicenceCheckResult(string Status, string? Key, string? Message);

/// <summary>
/// The free allowance and the subscription. Every Windows user gets <see cref="FreeTokens"/> tokens
/// of masked output free (about 4 characters a token, counted here, never sent anywhere); after
/// that masking needs a licence key. Scanning, editing and restoring are never counted. State lives
/// in plan.dat in the user's data folder, encrypted by the host (DPAPI) through
/// <paramref name="protect"/>/<paramref name="unprotect"/>, and is read from disk each time so the
/// engine and the Office fallback share one count.
/// </summary>
public sealed class LicenceManager
{
    public const long FreeTokens = 1_000_000;
    public const int GraceDays = 7;
    public const string PricingUrl = "https://api.pantelis.us/cw/";
    public const string FindUrl = "https://api.pantelis.us/cw/find";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(20);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    private sealed class State
    {
        public long Tokens { get; set; }
        public string? Key { get; set; }
        public DateTime? LastCheckUtc { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public string? Notice { get; set; }
    }

    private readonly string? _path;
    private readonly Func<byte[], byte[]>? _protect, _unprotect;
    private readonly ECDsa _publicKey;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string, LicenceCheckResult?>? _check;
    private readonly object _lock = new();
    private int _checking;
    private State? _memory;   // without a folder (tests)

    /// <param name="check">Asks the licence service about a key; null when unreachable. Null = never check online.</param>
    public LicenceManager(string? folder, Func<byte[], byte[]>? protect, Func<byte[], byte[]>? unprotect,
                          ECDsa? publicKey = null, Func<DateTime>? utcNow = null, Func<string, LicenceCheckResult?>? check = null)
    {
        _path = folder is null ? null : Path.Combine(folder, "plan.dat");
        _protect = protect;
        _unprotect = unprotect;
        _publicKey = publicKey ?? LicenceKey.ProductionKey();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _check = check;
    }

    /// <summary>Tokens a piece of masked output counts as: about 4 characters each, at least 1.</summary>
    public static long TokensFor(long chars) => chars <= 0 ? 0 : Math.Max(1, (chars + 3) / 4);

    private State Load()
    {
        State? s = null;
        if (_path is not null && _unprotect is not null && File.Exists(_path))
        {
            try { s = JsonSerializer.Deserialize<State>(_unprotect(File.ReadAllBytes(_path))); }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is CryptographicException || ex is UnauthorizedAccessException)
            {
                // Unreadable (tampered, or copied from another user): the allowance counts as used.
                s = _memory ?? new State { Tokens = FreeTokens };
            }
        }
        return s ?? _memory ?? new State();
    }

    private void Save(State s)
    {
        _memory = s;
        if (_path is null || _protect is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tmp = _path + ".tmp";
            File.WriteAllBytes(tmp, _protect(JsonSerializer.SerializeToUtf8Bytes(s)));
            if (File.Exists(_path)) File.Delete(_path);
            File.Move(tmp, _path);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is CryptographicException) { }
    }

    public LicenceStatus Status()
    {
        lock (_lock) return StatusOf(Load());
    }

    private LicencePayload? ValidLicence(State s)
    {
        var lic = LicenceKey.Verify(s.Key, _publicKey);
        return lic is not null && _utcNow() <= lic.Exp.ToUniversalTime().AddDays(GraceDays) ? lic : null;
    }

    private LicenceStatus StatusOf(State s)
    {
        long used = Math.Min(s.Tokens, FreeTokens);
        var lic = ValidLicence(s);
        if (lic is not null)
        {
            DateTime exp = lic.Exp.ToUniversalTime();
            string msg = _utcNow() <= exp
                ? $"Subscribed: unlimited masking. Paid through {exp.ToLocalTime():MMM d, yyyy}."
                : $"Subscribed, but the last payment hasn't come through. Masking keeps working until {exp.AddDays(GraceDays).ToLocalTime():MMM d}.";
            if (!string.IsNullOrEmpty(s.Notice)) msg += " " + s.Notice;
            return new LicenceStatus("subscribed", true, used, FreeTokens, exp, lic.Lid, msg);
        }
        string ended = !string.IsNullOrEmpty(s.Notice) ? s.Notice + " "
            : s.Key is not null ? "Your licence has ended. " : "";
        if (s.Tokens < FreeTokens)
            return new LicenceStatus("free", false, used, FreeTokens, null, null,
                $"{ended}Free: {used:N0} of {FreeTokens:N0} tokens used, {FreeTokens - used:N0} left. Then $5 a month.");
        return new LicenceStatus("limit", false, used, FreeTokens, null, null, ended + LimitMessage);
    }

    /// <summary>May the user produce masked output now?</summary>
    public bool CanUse()
    {
        bool hasKey;
        lock (_lock)
        {
            var s = Load();
            if (ValidLicence(s) is not null || s.Tokens < FreeTokens) { CheckInBackgroundIfDue(s); return true; }
            hasKey = s.Key is not null;
        }
        // Out of allowance with a key that lapsed: a renewal may be waiting at the licence service.
        if (hasKey && CheckNow())
            lock (_lock) return ValidLicence(Load()) is not null;
        return false;
    }

    /// <summary>Start a background check of the stored key if one is due (at startup).</summary>
    public void CheckSoon()
    {
        lock (_lock) CheckInBackgroundIfDue(Load());
    }

    /// <summary>Count masked output of <paramref name="chars"/> characters (after it was produced).</summary>
    public void Used(long chars)
    {
        long tokens = TokensFor(chars);
        if (tokens == 0) return;
        lock (_lock)
        {
            var s = Load();
            if (ValidLicence(s) is not null) return;   // subscribers aren't counted
            s.Tokens = Math.Min(long.MaxValue / 2, s.Tokens + tokens);
            Save(s);
        }
    }

    /// <summary>The message for refused output: what happened and how to go on.</summary>
    public static string LimitMessage =>
        $"You've used Cloakwing's {FreeTokens:N0} free tokens on this computer. Unlimited masking is $5 a month: " +
        $"subscribe at {PricingUrl} and your licence key arrives by email. Activate it in the Cloakwing app (Policy & audit tab, Plan), " +
        "or paste it to Claude and ask it to activate your Cloakwing licence. Scanning, editing and restoring keep working.";

    /// <summary>Activate a pasted key. Returns null on success, else what is wrong.</summary>
    public string? Activate(string key)
    {
        string clean = LicenceKey.Clean(key ?? "");
        var lic = LicenceKey.Verify(clean, _publicKey);
        if (lic is null) return "This licence key isn't valid. Copy the whole key from your email; it starts with CW1.";
        // Ask the service first when it can be reached: it may have a newer key, or know the key ended.
        var answer = _check?.Invoke(clean);
        if (answer is { Status: "ended" or "invalid" })
            return answer.Message ?? "This licence has ended. Subscribe again to get a new key.";
        if (answer?.Key is { } fresher && LicenceKey.Verify(fresher, _publicKey) is not null) clean = LicenceKey.Clean(fresher);
        else if (_utcNow() > lic.Exp.ToUniversalTime().AddDays(GraceDays))
            return "This licence key has expired. Open your licence page (the link in your email) for the current key.";
        lock (_lock)
        {
            var s = Load();
            s.Key = clean;
            s.Notice = answer?.Status == "suspended" ? answer.Message : null;
            if (answer is not null) s.LastCheckUtc = s.LastAttemptUtc = _utcNow();
            Save(s);
        }
        return null;
    }

    /// <summary>Remove the licence from this computer (the free allowance applies again, if any is left).</summary>
    public void Remove()
    {
        lock (_lock) { var s = Load(); s.Key = null; s.Notice = null; Save(s); }
    }

    private void CheckInBackgroundIfDue(State s)
    {
        if (_check is null || s.Key is null) return;
        DateTime now = _utcNow();
        if (s.LastCheckUtc is { } last && now - last < CheckEvery) return;
        if (s.LastAttemptUtc is { } tried && now - tried < RetryAfterFailure) return;
        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try { CheckNow(); }
            catch (Exception) { /* never let a check disturb masking */ }
            finally { Interlocked.Exchange(ref _checking, 0); }
        });
    }

    /// <summary>
    /// Ask the licence service about the stored key and apply the answer: a fresh key while paid,
    /// removal when it ended. Unreachable: nothing changes (the key works offline until its grace ends).
    /// Returns true when the service answered.
    /// </summary>
    public bool CheckNow()
    {
        if (_check is null) return false;
        string? key;
        lock (_lock)
        {
            var s = Load();
            key = s.Key;
            if (key is null) return false;
            s.LastAttemptUtc = _utcNow();
            Save(s);
        }
        var answer = _check(key);
        if (answer is null) return false;
        lock (_lock)
        {
            var s = Load();
            if (s.Key != key) return true;   // changed meanwhile
            s.LastCheckUtc = _utcNow();
            if (answer.Status is "ended" or "invalid")
            {
                s.Key = null;
                s.Notice = answer.Message ?? "Your licence has ended.";
            }
            else
            {
                if (answer.Key is { } fresh && LicenceKey.Verify(fresh, _publicKey) is not null) s.Key = LicenceKey.Clean(fresh);
                s.Notice = answer.Status == "suspended" ? answer.Message : null;
            }
            Save(s);
        }
        return true;
    }
}

/// <summary>
/// The online check: sends the licence key, and nothing else, to the licence service and reads
/// the answer. Any failure (offline, timeout, bad reply) returns null.
/// </summary>
public static class LicenceService
{
    public const string DefaultUrl = "https://api.pantelis.us/cw/licence/check";

    public static Func<string, LicenceCheckResult?> Checker(string? url = null)
    {
        string target = url ?? Environment.GetEnvironmentVariable("CW_LICENCE_URL") ?? DefaultUrl;
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        return key =>
        {
            try
            {
                var body = new JsonObject { ["key"] = key }.ToJsonString();
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var res = http.PostAsync(target, content).GetAwaiter().GetResult();
                if (!res.IsSuccessStatusCode) return null;
                var j = JsonNode.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult()) as JsonObject;
                string? status = (string?)j?["status"];
                if (status is null) return null;
                return new LicenceCheckResult(status, (string?)j!["key"], (string?)j["message"]);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException
                                           || ex is InvalidOperationException || ex is IOException)
            {
                return null;
            }
        };
    }
}
