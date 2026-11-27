using Velopack;
using Velopack.Sources;

namespace YouTubeApp.Services;

public enum UpdateResult { NotInstalled, UpToDate, Ready, Failed }

/// <summary>
/// Auto-updates from the project's GitHub Releases. Updates download quietly in the background, are
/// applied when the app closes, and the user can also restart right away from the banner.
/// Does nothing when the app wasn't installed with the installer (e.g. a local build).
/// </summary>
public static class UpdateService
{
    public const string RepoUrl = "https://github.com/rajeeell/youtube-winui";

    static UpdateManager? _manager;
    static UpdateInfo? _ready;

    static UpdateManager Manager => _manager ??= new UpdateManager(new GithubSource(RepoUrl, null, false));

    public static bool IsInstalled { get { try { return Manager.IsInstalled; } catch { return false; } } }

    /// <summary>The running version: the installed one, or this build's assembly version.</summary>
    public static string CurrentVersion
    {
        get
        {
            try { if (Manager.CurrentVersion is { } v) return v.ToString(); } catch { }
            var a = typeof(UpdateService).Assembly.GetName().Version;
            return a == null ? "?" : $"{a.Major}.{a.Minor}.{a.Build}";
        }
    }

    public static string? ReadyVersion => _ready?.TargetFullRelease.Version.ToString();
    public static DateTimeOffset? LastChecked { get; private set; }
    public static string? LastError { get; private set; }

    /// <summary>Checks for and downloads an update. Returns the new version if one is ready to install.</summary>
    public static async Task<string?> CheckAndDownloadAsync() =>
        await CheckAsync() == UpdateResult.Ready ? ReadyVersion : null;

    public static async Task<UpdateResult> CheckAsync()
    {
        if (_ready != null) return UpdateResult.Ready;
        try
        {
            if (!Manager.IsInstalled) return UpdateResult.NotInstalled;
            var info = await Manager.CheckForUpdatesAsync();
            LastChecked = DateTimeOffset.Now;
            LastError = null;
            if (info == null) return UpdateResult.UpToDate;
            await Manager.DownloadUpdatesAsync(info);
            _ready = info;
            Manager.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: true, restart: false);
            return UpdateResult.Ready;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Settings.Log("Update check failed: " + ex.Message);
            return UpdateResult.Failed;
        }
    }

    public static void RestartNow()
    {
        if (_manager != null && _ready != null) _manager.ApplyUpdatesAndRestart(_ready.TargetFullRelease);
    }
}
