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

    /// <summary>"system", "light" or "dark".</summary>
    public string Theme { get; set; } = "system";
    /// <summary>Home page section shown first: 0 For you, 1 Subscriptions, 2 Trending.</summary>
    public int HomeTab { get; set; }
    public bool SearchSuggestions { get; set; } = true;
    public double DefaultSpeed { get; set; } = 1.0;
    public bool ResumePlayback { get; set; } = true;
    public bool RestoreTabs { get; set; } = true;
    public int NotificationIntervalMinutes { get; set; } = 15;
    public bool NotificationSound { get; set; } = true;
    public bool ShowBellBadge { get; set; } = true;
    /// <summary>Closing the window hides FluentTube to the system tray so notifications keep arriving.</summary>
    public bool RunInBackground { get; set; }
    public bool BackgroundTipShown { get; set; }
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Audio for dubbed videos: "original", or a language code to prefer.</summary>
    public string AudioLanguage { get; set; } = "original";
    /// <summary>Ambient light around the player: 0 off, 1 soft, 2 normal, 3 strong.</summary>
    public int Ambient { get; set; } = 2;
    /// <summary>YouTube links from other apps open here (once FluentTube is also chosen in Windows).</summary>
    public bool OpenLinks { get; set; }
    public bool LinkTipShown { get; set; }
}

public static class Settings
{
#if TESTHOOKS
    public static string DataDir { get; } = TestHooks.DataDir;
#else
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentTube.Data");
#endif

    /// <summary>The app used to be called "YouTubeApp"; carry its settings, sign-in and history over once.</summary>
    static void MigrateOldDataDir()
    {
#if TESTHOOKS
        return;
#pragma warning disable CS0162
#endif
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
        catch (Exception ex)
        {
            Current = new();
            KeepDamaged(FilePath, ex);
        }
    }

    /// <summary>A file that can't be read is about to be replaced by a fresh one: keep a copy of it first.</summary>
    public static void KeepDamaged(string path, Exception ex)
    {
        Log($"Couldn't read {Path.GetFileName(path)} ({ex.Message}); keeping a copy as .damaged");
        try { File.Copy(path, path + ".damaged", overwrite: true); } catch { }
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
