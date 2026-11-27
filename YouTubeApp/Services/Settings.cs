using System.Text.Json;

namespace YouTubeApp.Services;

public sealed class AppSettings
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public List<string> OpenTabs { get; set; } = new();
    public int SelectedTab { get; set; }
    public double Volume { get; set; } = 0.8;
    public int PreferredQuality { get; set; } = 1080;
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public bool Autoplay { get; set; } = true;
    public bool CaptionsEnabled { get; set; }
    public string CaptionLanguage { get; set; } = "en";
    /// <summary>Caption text size multiplier (0.75 small … 1.5 extra large).</summary>
    public double CaptionScale { get; set; } = 1.0;
    /// <summary>How many caption lines show at once (earlier lines stay above the current one).</summary>
    public int CaptionLines { get; set; } = 2;
    public bool TheaterMode { get; set; }
    public bool PauseHistory { get; set; }
    public bool DesktopNotifications { get; set; } = true;
    public DateTimeOffset? NotificationsSeenAt { get; set; }
    public DateTimeOffset? NotifiedUpTo { get; set; }
}

public static class Settings
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentTube.Data");

    /// <summary>The app used to be called "YouTubeApp"; carry its settings, sign-in and history over once.</summary>
    static void MigrateOldDataDir()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YouTubeApp");
            if (Directory.Exists(old) && !Directory.Exists(DataDir) && File.Exists(Path.Combine(old, "settings.json")))
                Directory.Move(old, DataDir);
        }
        catch { /* best effort */ }
    }

    static string FilePath => Path.Combine(DataDir, "settings.json");
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        MigrateOldDataDir();
        try
        {
            Directory.CreateDirectory(DataDir);
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new();
        }
        catch { Current = new(); }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* best effort */ }
    }

    public static void Log(string message)
    {
        try { File.AppendAllText(Path.Combine(DataDir, "log.txt"), $"[{DateTime.Now:u}] {message}{Environment.NewLine}"); }
        catch { }
    }
}
