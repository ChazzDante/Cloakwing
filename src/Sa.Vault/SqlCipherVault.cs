using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Cloakwing.Masking;

/// <summary>
/// DPAPI-wrapped key protector for the SQLCipher vault key. The 32-byte key is random, encrypted
/// with DPAPI (CurrentUser scope), and stored as a blob in the per-user data folder. The plaintext
/// key is never written to disk.
/// </summary>
public sealed class DpapiKeyProtector
{
    private readonly string _keyFilePath;

    public DpapiKeyProtector(string appDataFolder) =>
        _keyFilePath = Path.Combine(appDataFolder, "vault.key");

    /// <summary>Return the vault key (generating + persisting a wrapped key on first use).</summary>
    public byte[] GetOrCreateKey()
    {
        if (File.Exists(_keyFilePath))
        {
            var wrapped = File.ReadAllBytes(_keyFilePath);
            return ProtectedData.Unprotect(wrapped, null, DataProtectionScope.CurrentUser);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var blob = ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_keyFilePath, blob);
        return key;
    }
}

/// <summary>
/// Production vault: SQLCipher-encrypted SQLite via Microsoft.Data.Sqlite (the connection string
/// "Password" becomes PRAGMA key). Schema: sessions, mappings (value→placeholder), audit (handled
/// by the hash-chained log; this table persists it).
/// </summary>
public sealed class SqlCipherVault : IVault
{
    private readonly SqliteConnection _db;

    public SqlCipherVault(string dbPath, byte[] key)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Password = Convert.ToBase64String(key),
        };
        _db = new SqliteConnection(cs.ToString());

        // Microsoft.Data.Sqlite's SqliteConnection static initializer runs Batteries_V2.Init(),
        // which selects the plaintext e_sqlite3 provider (transitive via bundle_e_sqlite3). Override
        // it to SQLCipher immediately before opening the connection so PRAGMA key is honored.
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlcipher());

        _db.Open();
        InitSchema();
    }

    private void InitSchema()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY, policy TEXT, project TEXT,
                created_utc TEXT, expires_utc TEXT, fingerprint TEXT);
            CREATE TABLE IF NOT EXISTS mappings (
                session_id TEXT, value TEXT, entity_type TEXT, placeholder TEXT,
                PRIMARY KEY (session_id, value, entity_type));
            CREATE UNIQUE INDEX IF NOT EXISTS idx_placeholder ON mappings (session_id, placeholder);
            """;
        cmd.ExecuteNonQuery();
    }

    public string CreateSession(string policyName, string? projectId, int expiryDays, string? fingerprint)
    {
        var id = "ses_" + Guid.NewGuid().ToString("N");
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO sessions VALUES ($id,$policy,$project,$created,$expires,$fp)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$policy", policyName);
        cmd.Parameters.AddWithValue("$project", (object?)projectId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$expires", DateTimeOffset.UtcNow.AddDays(expiryDays).ToString("O"));
        cmd.Parameters.AddWithValue("$fp", (object?)fingerprint ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return id;
    }

    public Session? GetSession(string sessionId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT policy, project, created_utc, expires_utc, fingerprint FROM sessions WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", sessionId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new Session
        {
            Id = sessionId,
            PolicyName = r.GetString(0),
            ProjectId = r.IsDBNull(1) ? null : r.GetString(1),
            CreatedUtc = DateTimeOffset.Parse(r.GetString(2)),
            ExpiresUtc = DateTimeOffset.Parse(r.GetString(3)),
            Fingerprint = r.IsDBNull(4) ? null : r.GetString(4),
        };
    }

    public string? LookupPlaceholder(string sessionId, string value, string entityType)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT placeholder FROM mappings WHERE session_id=$s AND value=$v AND entity_type=$e";
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$e", entityType);
        return cmd.ExecuteScalar() as string;
    }

    public bool StoreMapping(string sessionId, string value, string entityType, string placeholder)
    {
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO mappings VALUES ($s,$v,$e,$p)";
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.Parameters.AddWithValue("$e", entityType);
            cmd.Parameters.AddWithValue("$p", placeholder);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException) { return false; } // placeholder collision (unique index)
    }

    public string? LookupOriginal(string sessionId, string placeholder)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value FROM mappings WHERE session_id=$s AND placeholder=$p";
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$p", placeholder);
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<VaultMapping> ListMappings(string sessionId)
    {
        var list = new List<VaultMapping>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value, entity_type, placeholder FROM mappings WHERE session_id=$s";
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new VaultMapping(r.GetString(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    public IReadOnlyList<SessionMatch> MatchSessions(IReadOnlyCollection<string> placeholders)
    {
        var counts = new Dictionary<string, (int Known, DateTimeOffset Created, DateTimeOffset Expires)>();
        var list = placeholders.Distinct(StringComparer.Ordinal).ToList();
        const int Chunk = 400;   // SQLite allows 999 parameters per statement
        for (int at = 0; at < list.Count; at += Chunk)
        {
            var part = list.Skip(at).Take(Chunk).ToList();
            using var cmd = _db.CreateCommand();
            var names = new List<string>();
            for (int i = 0; i < part.Count; i++)
            {
                names.Add("$p" + i);
                cmd.Parameters.AddWithValue("$p" + i, part[i]);
            }
            cmd.CommandText =
                "SELECT m.session_id, COUNT(*), s.created_utc, s.expires_utc FROM mappings m " +
                "JOIN sessions s ON s.id = m.session_id " +
                $"WHERE m.placeholder IN ({string.Join(",", names)}) GROUP BY m.session_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                int n = r.GetInt32(1);
                var created = DateTimeOffset.Parse(r.GetString(2));
                var expires = DateTimeOffset.Parse(r.GetString(3));
                counts[id] = counts.TryGetValue(id, out var c) ? (c.Known + n, created, expires) : (n, created, expires);
            }
        }
        return counts.Where(kv => kv.Value.Expires > DateTimeOffset.UtcNow)
                     .Select(kv => new SessionMatch(kv.Key, kv.Value.Known, kv.Value.Created)).ToList();
    }

    /// <summary>One transaction for a whole masking run: thousands of inserts commit once.</summary>
    public IDisposable BeginBatch()
    {
        if (_batchDepth++ == 0) Exec("BEGIN");
        return new Batch(this);
    }

    private int _batchDepth;

    private void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private sealed class Batch(SqlCipherVault vault) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (--vault._batchDepth == 0) vault.Exec("COMMIT");
        }
    }

    public void Dispose() => _db.Dispose();
}
