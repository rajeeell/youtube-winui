using Velopack;
using Velopack.Sources;

namespace YouTubeApp.Services;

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

    public static string? CurrentVersion => _manager?.CurrentVersion?.ToString();

    /// <summary>Checks for and downloads an update. Returns the new version if one is ready to install.</summary>
    public static async Task<string?> CheckAndDownloadAsync()
    {
        try
        {
            _manager ??= new UpdateManager(new GithubSource(RepoUrl, null, false));
            if (!_manager.IsInstalled) return null;
            var info = await _manager.CheckForUpdatesAsync();
            if (info == null) return null;
            await _manager.DownloadUpdatesAsync(info);
            _ready = info;
            _manager.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: true, restart: false);
            return info.TargetFullRelease.Version.ToString();
        }
        catch (Exception ex)
        {
            Settings.Log("Update check failed: " + ex.Message);
            return null;
        }
    }

    public static void RestartNow()
    {
        if (_manager != null && _ready != null) _manager.ApplyUpdatesAndRestart(_ready.TargetFullRelease);
    }
}
