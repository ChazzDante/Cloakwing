using System.Text;
using System.Text.Json;

namespace Cloakwing.Audit;

/// <summary>
/// The audit trail on disk: one JSON object per line, append-only, each line chained to the one
/// before it. A line is <c>{"prev":"...","hash":"...","entry":{...}}</c> where
/// <c>hash = sha256(prev + "|" + entry JSON)</c> and the first <c>prev</c> is "GENESIS" (the same
/// rule as <see cref="HashChainAuditLog"/>). Changing, removing or reordering a line breaks every
/// hash after it. Entries hold hashes, types and counts only, never original values.
/// </summary>
public sealed class JsonlAuditLog : IAuditLog
{
    private readonly string _path;
    private readonly object _lock = new();
    private string _last = "GENESIS";
    private int _count;

    public JsonlAuditLog(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (!File.Exists(path)) return;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.Length == 0) continue;
            _count++;
            try
            {
                using var doc = JsonDocument.Parse(line);
                _last = doc.RootElement.GetProperty("hash").GetString() ?? _last;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // A damaged line: keep appending after it. Verify() reports the break.
            }
        }
    }

    public string FilePath => _path;

    public string Append(AuditEntry data)
    {
        lock (_lock)
        {
            string entry = data.SerializeForHash();
            string hash = HashChainAuditLog.ComputeHash(_last, entry);
            string line = "{\"prev\":" + JsonSerializer.Serialize(_last) + ",\"hash\":" + JsonSerializer.Serialize(hash) +
                          ",\"entry\":" + entry + "}\n";
            using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            _last = hash;
            _count++;
            return hash;
        }
    }

    public int Count { get { lock (_lock) return _count; } }

    public bool Verify() { lock (_lock) return VerifyFile(_path).Ok; }

    /// <summary>Recompute the whole chain of a log file. Reports the first line that does not fit.</summary>
    public static (bool Ok, int Entries, int BadLine, string Message) VerifyFile(string path)
    {
        if (!File.Exists(path)) return (true, 0, 0, "no audit log yet");
        string prev = "GENESIS";
        int n = 0;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.Length == 0) continue;
            n++;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string linePrev = root.GetProperty("prev").GetString() ?? "";
                string hash = root.GetProperty("hash").GetString() ?? "";
                string entry = root.GetProperty("entry").GetRawText();
                if (linePrev != prev) return (false, n, n, $"line {n}: does not follow the line before it (a line was removed, added or reordered)");
                if (hash != HashChainAuditLog.ComputeHash(prev, entry)) return (false, n, n, $"line {n}: the entry was changed after it was written");
                prev = hash;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return (false, n, n, $"line {n}: not a valid audit line");
            }
        }
        return (true, n, 0, $"{n} entries, chain intact");
    }
}
