using System.IO;
using System.Text.Json;

namespace Cloakwing.App;

/// <summary>A masking session the user created, remembered so it can be picked on the Rehydrate tab.</summary>
public sealed class SessionEntry
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public int Entries { get; set; }
}

/// <summary>
/// Per-user UI preferences (theme, recent files, last folders, recent sessions), stored as JSON in
/// %LOCALAPPDATA%\Cloakwing. Holds file paths and session ids only — never document content.
/// </summary>
public sealed class AppSettings
{
    private const int MaxRecent = 8;
    private const int MaxSessions = 30;

    public string Theme { get; set; } = "system";          // system | light | dark
    public List<string> RecentFiles { get; set; } = new();
    public string? LastOpenFolder { get; set; }
    public string? LastSaveFolder { get; set; }
    public string MaskStyle { get; set; } = "token";        // token | realistic
    public List<SessionEntry> Sessions { get; set; } = new();
    /// <summary>The user answered "Not now" to the Word/Excel offer; it is not shown again.</summary>
    public bool OfficeOfferDismissed { get; set; }
    /// <summary>The user turned the sidebar off in Settings: no reminder in the header either.</summary>
    public bool OfficeTurnedOff { get; set; }
    /// <summary>"Not now" on the donation bar hides it until this time.</summary>
    public DateTime? SupportBarHiddenUntilUtc { get; set; }

    // Same folder as the host's data; SA_DATA_DIR redirects both (tests).
    private static string FilePath => Path.Combine(UserDataFolder.Resolve(), "ui-settings.json");

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Current = new AppSettings(); // unreadable settings are not worth failing startup over
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preferences are best-effort; the app keeps working with in-memory values.
        }
    }

    public void AddRecentFile(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > MaxRecent) RecentFiles.RemoveRange(MaxRecent, RecentFiles.Count - MaxRecent);
        LastOpenFolder = Path.GetDirectoryName(path);
        Save();
    }

    public void RemoveRecentFile(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Save();
    }

    public void AddSession(string id, string source, int entries)
    {
        Sessions.RemoveAll(s => s.Id == id);
        Sessions.Insert(0, new SessionEntry { Id = id, Source = source, CreatedUtc = DateTime.UtcNow, Entries = entries });
        if (Sessions.Count > MaxSessions) Sessions.RemoveRange(MaxSessions, Sessions.Count - MaxSessions);
        Save();
    }
}
