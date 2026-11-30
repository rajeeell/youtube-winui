using System.Runtime.InteropServices;
using FluentTubeLink;
using Microsoft.Win32;

namespace YouTubeApp.Services;

/// <summary>
/// Opening YouTube links from other apps (WhatsApp, mail, Discord…). Windows can't give one app just the YouTube links, so
/// FluentTube offers itself for all web links and a small helper (LinkHelper/) passes everything that isn't YouTube on to
/// the browser. Off until it's turned on in Settings, and Windows only uses it once it's chosen there too.
/// </summary>
public static class LinkService
{
    const string OwnId = "FluentTubeURL", AppName = "FluentTube", HelperName = "FluentTubeLink.exe";
    public const string OpenArg = "--open";

#if TESTHOOKS
    const string SoftwareKey = @"Software\FluentTube.Test\Software";   // test builds never touch the real entries
#else
    const string SoftwareKey = "Software";
#endif

    // outside the app's own folder, which is swapped out during updates: links have to keep working then
    static string Dir => Path.Combine(Settings.DataDir, "link");
    static string HelperPath => Path.Combine(Dir, HelperName);
    static string ConfigPath => Path.Combine(Dir, "link.ini");
    static string BundledHelper => Path.Combine(AppContext.BaseDirectory, "Link", HelperName);

    public sealed record BrowserInfo(string Id, string Name, string Command);

    // ================= state =================

    /// <summary>Registered with Windows (which still needs to be told to use it).</summary>
    public static bool IsRegistered
    {
        get
        {
            try { using var k = Registry.CurrentUser.OpenSubKey($@"{SoftwareKey}\RegisteredApplications"); return k?.GetValue(AppName) is string; }
            catch { return false; }
        }
    }

    /// <summary>Windows sends web links to FluentTube.</summary>
    public static bool IsChosen => ChosenFor("https") == OwnId || ChosenFor("http") == OwnId;

    /// <summary>Chosen for https, which is what nearly every link is. (Plain http alone isn't enough.)</summary>
    public static bool IsWorking => ChosenFor("https") == OwnId;

    static string? ChosenFor(string scheme)
    {
        // newer Windows 11 versions keep the choice in UserChoiceLatest
        foreach (var path in new[] { @"UserChoiceLatest\ProgId", "UserChoice" })
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey($@"{SoftwareKey}\Microsoft\Windows\Shell\Associations\UrlAssociations\{scheme}\{path}");
                if (k?.GetValue("ProgId") is string { Length: > 0 } id) return id;
            }
            catch { }
        }
        return null;
    }

    public static string Mode => LinkConfig.Load(ConfigPath).Mode;
    public static string BrowserId => LinkConfig.Load(ConfigPath).BrowserId;

    public static void SetMode(string mode) => Change(c => c.Mode = mode);

    public static void SetBrowser(BrowserInfo b) => Change(c => { c.BrowserId = b.Id; c.BrowserName = b.Name; c.BrowserCommand = b.Command; });

    static void Change(Action<LinkConfig> change)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var c = LinkConfig.Load(ConfigPath);
            change(c);
            c.Save(ConfigPath);
        }
        catch (Exception ex) { Settings.Log("Links: " + ex.Message); }
    }

    /// <summary>The installed browsers the other links can go to.</summary>
    public static List<BrowserInfo> Browsers()
    {
        var found = new List<BrowserInfo>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var clients = root.OpenSubKey(@"Software\Clients\StartMenuInternet");
                foreach (var name in clients?.GetSubKeyNames() ?? [])
                {
                    using var caps = clients!.OpenSubKey(name + @"\Capabilities");
                    using var urls = caps?.OpenSubKey("URLAssociations");
                    if (urls?.GetValue("https") is not string id || id == OwnId || id.Length == 0) continue;
                    using var cmd = Registry.ClassesRoot.OpenSubKey(id + @"\shell\open\command");
                    if (cmd?.GetValue(null) is not string { Length: > 0 } command) continue;
                    if (BrowserCommand.FromCommand(command, "https://example.com/") is not { } step) continue;   // uninstalled
                    var title = caps!.GetValue("ApplicationName") as string;
                    if (string.IsNullOrWhiteSpace(title) || title.StartsWith('@')) title = name;
                    if (!found.Any(f => f.Id == id || BrowserCommand.FromCommand(f.Command, "https://example.com/")?.File.Equals(step.File, StringComparison.OrdinalIgnoreCase) == true))
                        found.Add(new BrowserInfo(id, title, command));
                }
            }
            catch (Exception ex) { Settings.Log("Browsers: " + ex.Message); }
        }
        return found.OrderBy(b => b.Name).ToList();
    }

    // ================= on and off =================

    /// <summary>Installs the helper and offers FluentTube to Windows for web links. Null when it worked, otherwise what went wrong.</summary>
    public static string? TurnOn()
    {
        try
        {
            var current = ChosenFor("https");
            var browsers = Browsers();
            InstallHelper();
            Change(c =>
            {
                c.AppPath = StartupService.ExePath();
                if (c.Mode == LinkConfig.Browser) c.Mode = LinkConfig.Ask;   // it was turned off before
                var keep = browsers.FirstOrDefault(b => b.Id == current) ?? browsers.FirstOrDefault(b => b.Id == c.BrowserId)
                    ?? browsers.FirstOrDefault(b => b.Id == "MSEdgeHTM") ?? browsers.FirstOrDefault();
                if (keep != null) (c.BrowserId, c.BrowserName, c.BrowserCommand) = (keep.Id, keep.Name, keep.Command);
            });
            if (!File.Exists(ConfigPath)) return "FluentTube couldn't save its link settings.";
            Register();
            return null;
        }
        catch (Exception ex)
        {
            Settings.Log("Turning links on: " + ex);
            return ex.Message;
        }
    }

    /// <summary>
    /// While Windows still sends links here they have to go somewhere, so the helper stays and passes all of them to the
    /// browser. Once something else is chosen in Windows, everything is removed (see <see cref="Maintain"/>).
    /// </summary>
    public static void TurnOff()
    {
        if (IsChosen) SetMode(LinkConfig.Browser);
        else Remove();
    }

    /// <summary>Every start: bring the helper up to date, or clean up after it was turned off.</summary>
    public static void Maintain()
    {
        try
        {
            if (!IsRegistered) return;
            if (!Settings.Current.OpenLinks && !IsChosen) { Remove(); return; }
            InstallHelper();   // also when it's off but still chosen in Windows: every link depends on it
            var app = StartupService.ExePath();
            if (LinkConfig.Load(ConfigPath).AppPath != app) Change(c => c.AppPath = app);
        }
        catch (Exception ex) { Settings.Log("Links: " + ex.Message); }
    }

    static void InstallHelper()
    {
        Directory.CreateDirectory(Dir);
        DeleteLeftovers();
        var bundled = File.ReadAllBytes(BundledHelper);
        if (File.Exists(HelperPath) && File.ReadAllBytes(HelperPath).AsSpan().SequenceEqual(bundled)) return;
        var tmp = HelperPath + ".new";
        File.WriteAllBytes(tmp, bundled);
        if (!File.Exists(HelperPath)) { File.Move(tmp, HelperPath); return; }
        try { File.Replace(tmp, HelperPath, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // it's running (a question is open): a running program can be renamed, though not overwritten
            var aside = $"{HelperPath}.{Guid.NewGuid():N}.old";
            File.Move(HelperPath, aside);
            try { File.Move(tmp, HelperPath); }
            catch { File.Move(aside, HelperPath); throw; }
        }
    }

    /// <summary>Earlier copies of the helper that were still running when it was replaced, and unfinished writes.</summary>
    static void DeleteLeftovers()
    {
        foreach (var f in Directory.GetFiles(Dir))
            if (f != HelperPath && f != ConfigPath) try { File.Delete(f); } catch { /* still running */ }
    }

    static void Register()
    {
        var command = $"\"{HelperPath}\" \"%1\"";
        using (var k = Create($@"Classes\{OwnId}"))
        {
            k.SetValue(null, "FluentTube link");
            k.SetValue("URL Protocol", "");
        }
        using (var k = Create($@"Classes\{OwnId}\Application"))
        {
            k.SetValue("ApplicationName", AppName);
            k.SetValue("ApplicationIcon", $"{HelperPath},0");
        }
        using (var k = Create($@"Classes\{OwnId}\DefaultIcon")) k.SetValue(null, $"\"{HelperPath}\",0");
        using (var k = Create($@"Classes\{OwnId}\shell\open\command")) k.SetValue(null, command);
        using (var k = Create(@"FluentTube\Capabilities"))
        {
            k.SetValue("ApplicationName", AppName);
            k.SetValue("ApplicationDescription", "Opens YouTube links in FluentTube and every other link in your browser.");
            k.SetValue("ApplicationIcon", $"{HelperPath},0");
        }
        using (var k = Create(@"FluentTube\Capabilities\URLAssociations"))
        {
            k.SetValue("http", OwnId);
            k.SetValue("https", OwnId);
        }
        using (var k = Create("RegisteredApplications")) k.SetValue(AppName, $@"{SoftwareKey}\FluentTube\Capabilities");
        Announce();
    }

    static RegistryKey Create(string path) => Registry.CurrentUser.CreateSubKey($@"{SoftwareKey}\{path}");

    /// <summary>Takes back everything <see cref="Register"/> did. Also runs when FluentTube is uninstalled.</summary>
    public static void Remove()
    {
        try
        {
            if (!IsRegistered && !Directory.Exists(Dir)) return;
            Directory.CreateDirectory(Dir);
            using (var k = Registry.CurrentUser.OpenSubKey($@"{SoftwareKey}\RegisteredApplications", writable: true)) k?.DeleteValue(AppName, throwOnMissingValue: false);
            Registry.CurrentUser.DeleteSubKeyTree($@"{SoftwareKey}\FluentTube\Capabilities", throwOnMissingSubKey: false);
            using (var k = Registry.CurrentUser.OpenSubKey($@"{SoftwareKey}\FluentTube"))
                if (k is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey($@"{SoftwareKey}\FluentTube", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree($@"{SoftwareKey}\Classes\{OwnId}", throwOnMissingSubKey: false);
            Announce();
            foreach (var f in Directory.GetFiles(Dir)) try { File.Delete(f); } catch { /* in use: harmless */ }
            try { Directory.Delete(Dir); } catch { }
        }
        catch (Exception ex) { Settings.Log("Removing links: " + ex.Message); }
    }

    static void Announce() => SHChangeNotify(0x08000000, 0, 0, 0);   // file and link types changed

    /// <summary>FluentTube's page in Windows' Default apps, where links are assigned to it.</summary>
    public static async void OpenWindowsSettings() =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:defaultapps?registeredAppUser=" + AppName));

    // ================= links coming in =================

    /// <summary>The link in "FluentTube.exe --open link", or null.</summary>
    public static string? LinkIn(string? commandLine)
    {
        if (commandLine == null) return null;
        var i = commandLine.IndexOf(OpenArg + " ", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? null : LinkRules.Clean(commandLine[(i + OpenArg.Length)..].Trim().Trim('"'));
    }

    public static string? LinkIn(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals(OpenArg, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? LinkRules.Clean(args[i + 1]) : null;
    }

    /// <summary>The page for a link, or null if it isn't one FluentTube shows.</summary>
    public static string? RouteFor(string link) => LinkRules.Parse(link) switch
    {
        ["home", ..] => Models.Routes.Home,
        ["watch", var id, var list, var time] => Models.Routes.Watch(id, Models.Routes.ParseTimestamp("?t=" + time), list),
        ["shorts", var id, ..] => Models.Routes.Shorts(id),
        ["playlist", var id, ..] => Models.Routes.Playlist(id),
        ["channel", var id, ..] => Models.Routes.Channel(id),
        ["search", var text, ..] => Models.Routes.Search(text),
        _ => null,
    };

    /// <summary>Hands a link FluentTube can't show to the browser (through the helper, so it can't come back here).</summary>
    public static void OpenInBrowser(string link)
    {
        try
        {
            if (!File.Exists(HelperPath))
            {
                if (!IsChosen) _ = Windows.System.Launcher.LaunchUriAsync(new Uri(link));
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HelperPath, $"--browser \"{link}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) { Settings.Log("Link to browser: " + ex.Message); }
    }

    [DllImport("shell32.dll")]
    static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
