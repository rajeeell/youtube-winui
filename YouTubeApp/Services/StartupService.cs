using Microsoft.Win32;

namespace YouTubeApp.Services;

/// <summary>"Start with Windows": a per-user Run entry that starts FluentTube quietly in the system tray.</summary>
public static class StartupService
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "FluentTube";
    public const string BackgroundArg = "--background";

    /// <summary>True when this launch came from the Run entry (start hidden in the tray).</summary>
    public static bool LaunchedInBackground =>
        Environment.GetCommandLineArgs().Any(a => a.Equals(BackgroundArg, StringComparison.OrdinalIgnoreCase));

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue(ValueName) is string;
            }
            catch { return false; }
        }
    }

    public static void SetEnabled(bool on)
    {
#if TESTHOOKS
        return;
#pragma warning disable CS0162
#endif
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue(ValueName, $"\"{ExePath()}\" {BackgroundArg}");
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { Settings.Log("Start with Windows: " + ex.Message); }
    }

    /// <summary>The installer's launcher (survives updates) when installed, otherwise this exe.</summary>
    internal static string ExePath()
    {
        var current = AppContext.BaseDirectory.TrimEnd('\\');
        var root = Path.GetDirectoryName(current);
        var stub = root == null ? null : Path.Combine(root, "FluentTube.exe");
        return Path.GetFileName(current).Equals("current", StringComparison.OrdinalIgnoreCase) && File.Exists(stub)
            ? stub!
            : Environment.ProcessPath ?? Path.Combine(current, "FluentTube.exe");
    }
}
