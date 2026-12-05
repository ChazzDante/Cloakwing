using System.Text.Json;

namespace Cloakwing.Decision;

/// <summary>
/// One remembered decision. Two kinds:
///  - a group decision (Kind ""): mask or keep values of this type, format and context, from a row
///    ticked or unticked in the review list;
///  - a place decision (Kind "place"): mask or keep whatever is written in this format at this
///    location (a column header, or the label words before a value), from the user's manual edits.
/// No values are stored, only formats, headers and label words.
/// </summary>
public sealed class LearnedPattern
{
    public string Kind { get; set; } = "";
    public string Type { get; set; } = "";
    public string Shape { get; set; } = "*";
    public string Context { get; set; } = "";
    /// <summary>Place decisions: the context is a spreadsheet column/row header (else label words).</summary>
    public bool IsHeader { get; set; }
    public bool Mask { get; set; }
    /// <summary>How many values the user has decided on with this pattern.</summary>
    public int Seen { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// The user's remembered decisions, applied when the next document is scanned so the same choices
/// are made again. Group decisions pre-select a review row; place decisions mask or keep values by
/// where they are and how they are written, including values the scan itself did not flag.
/// The host encrypts the file (DPAPI, current user) through <paramref name="protect"/>/
/// <paramref name="unprotect"/>; without them nothing is written to disk.
/// </summary>
public sealed class LearnedPatterns
{
    private readonly string? _path;
    private readonly Func<byte[], byte[]>? _protect;
    private readonly Dictionary<string, LearnedPattern> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LearnedPattern> _places = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public LearnedPatterns(string? folder = null, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
    {
        if (folder is null || protect is null || unprotect is null) return;
        _path = Path.Combine(folder, "learned-patterns.dat");
        _protect = protect;
        try
        {
            if (!File.Exists(_path)) return;
            var list = JsonSerializer.Deserialize<List<LearnedPattern>>(unprotect(File.ReadAllBytes(_path))) ?? new();
            foreach (var p in list)
            {
                if (p.Kind == "place") _places[PlaceKey(p.Context, p.IsHeader, p.Shape)] = p;
                else _items[Key(p.Type, p.Shape, p.Context)] = p;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            // Unreadable memory is rebuilt from new decisions.
        }
    }

    /// <summary>Group and place decisions together.</summary>
    public int Count { get { lock (_lock) return _items.Count + _places.Count; } }

    private static string Key(string type, string shape, string context) =>
        type + "|" + shape + "|" + Norm(context);

    private static string PlaceKey(string context, bool isHeader, string shape) =>
        (isHeader ? "header|" : "label|") + Norm(context) + "|" + shape;

    private static string Norm(string context) => context.Trim().ToLowerInvariant();

    public bool? Lookup(string type, string shape, string context)
    {
        lock (_lock)
            return _items.TryGetValue(Key(type, shape, context), out var p) ? p.Mask : null;
    }

    public void Record(string type, string shape, string context, bool mask, int count)
    {
        lock (_lock)
        {
            string key = Key(type, shape, context);
            if (!_items.TryGetValue(key, out var p))
                _items[key] = p = new LearnedPattern { Type = type, Shape = shape, Context = Norm(context) };
            p.Mask = mask;                    // the latest decision wins
            p.Seen += Math.Max(1, count);
            p.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Remember a manual edit by place: values written in <paramref name="shape"/> under the header
    /// (or after the label words) <paramref name="context"/> are masked or kept from now on. An empty
    /// context with a specific ID format means "anywhere". The latest decision wins.
    /// </summary>
    public void RecordPlace(string context, bool isHeader, string shape, string type, bool mask, int count)
    {
        lock (_lock)
        {
            string key = PlaceKey(context, isHeader, shape);
            if (!_places.TryGetValue(key, out var p))
                _places[key] = p = new LearnedPattern { Kind = "place", Context = Norm(context), IsHeader = isHeader, Shape = shape };
            p.Type = type;
            p.Mask = mask;
            p.Seen += Math.Max(1, count);
            p.UpdatedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>The remembered place decisions (copies).</summary>
    public IReadOnlyList<LearnedPattern> Places()
    {
        lock (_lock)
            return _places.Values.Select(p => new LearnedPattern
            {
                Kind = p.Kind, Type = p.Type, Shape = p.Shape, Context = p.Context, IsHeader = p.IsHeader,
                Mask = p.Mask, Seen = p.Seen, UpdatedUtc = p.UpdatedUtc,
            }).ToList();
    }

    public void Save()
    {
        if (_path is null || _protect is null) return;
        try
        {
            byte[] plain;
            lock (_lock) plain = JsonSerializer.SerializeToUtf8Bytes(_items.Values.Concat(_places.Values).ToList());
            File.WriteAllBytes(_path, _protect(plain));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            // Best-effort, like the decision model's own persistence.
        }
    }

    /// <summary>Forget every remembered decision.</summary>
    public void Clear()
    {
        lock (_lock) { _items.Clear(); _places.Clear(); }
        if (_path is not null && File.Exists(_path)) File.Delete(_path);
    }
}
