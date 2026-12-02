#if TESTHOOKS
using System.Collections;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using YouTubeApp.Pages;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;

namespace YouTubeApp.Services;

/// <summary>
/// Only in builds made with -p:TestHooks=true, never in releases. Such a build keeps its data in its own folder,
/// is signed out, shows no notifications, never updates itself or touches the registry (apart from links, which use a
/// place of their own: HKCU\Software\FluentTube.Test), and is driven over a pipe.
/// </summary>
public static class TestHooks
{
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("FLUENTTUBE_TEST_DATA")
        ?? throw new InvalidOperationException("Test builds need FLUENTTUBE_TEST_DATA.");

    public static void Start(DispatcherQueue dq) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeServerStream("FluentTube.Test", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync();
                using var r = new StreamReader(pipe, leaveOpen: true);
                using var w = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var line = await r.ReadLineAsync() ?? "";
                var done = new TaskCompletionSource<string>();
                dq.TryEnqueue(() => { try { done.SetResult(JsonSerializer.Serialize(Run(line))); } catch (Exception ex) { done.SetResult(JsonSerializer.Serialize(new { error = ex.ToString() })); } });
                await w.WriteLineAsync(await done.Task);
            }
            catch (Exception ex) { Settings.Log("Test pipe: " + ex.Message); await Task.Delay(100); }
        }
    });

    static readonly List<(string Kind, WeakReference Ref)> Alive = new();
    public static void Track(object o) { lock (Alive) Alive.Add((o.GetType().Name, new WeakReference(o))); }

    static object Memory()
    {
        for (var i = 0; i < 4; i++) { GC.Collect(2, GCCollectionMode.Aggressive, true, true); GC.WaitForPendingFinalizers(); }
        var p = System.Diagnostics.Process.GetCurrentProcess();
        lock (Alive)
            return new
            {
                managedMB = GC.GetTotalMemory(false) / 1048576.0, privateMB = p.PrivateMemorySize64 / 1048576.0, handles = p.HandleCount, threads = p.Threads.Count,
                alive = string.Join(", ", Alive.GroupBy(a => a.Kind).Select(g => $"{g.Key} {g.Count(x => x.Ref.IsAlive)}/{g.Count()}")),
            };
    }

    static object? Run(string line)
    {
        if (line == "mem") return Memory();
        var p = line.Split(' ', 2);
        var arg = p.Length > 1 ? p[1] : "";
        var win = App.MainWindow;
        var page = win.ActiveShell?.CurrentPage;
        switch (p[0])
        {
            case "nav": win.ActiveShell!.Navigate(arg); return "ok";
            case "open": win.OpenTab(arg); return "ok";
            case "openbg": win.OpenTab(arg, select: false, nextToCurrent: true); return "ok";
            case "tab": win.TestTabs.SelectedIndex = int.Parse(arg); return "ok";
            case "close": if (win.TestTabs.SelectedItem is TabViewItem t) win.CloseTab(t); return "ok";
            case "tabs": return new { selected = win.TestTabs.SelectedIndex, routes = win.TestTabs.TabItems.OfType<TabViewItem>().Select(i => (i.Tag as TabShell)?.CurrentRoute), titles = win.TestTabs.TabItems.OfType<TabViewItem>().Select(i => i.Header?.ToString()) };
            case "back": win.ActiveShell!.GoBack(); return "ok";
            case "reload": win.ActiveShell!.Reload(); return "ok";
            case "key":
                var k = arg.Split(' ');
                return (page as IKeyHandler)?.HandleKey((VirtualKey)int.Parse(k[0]), k.Length > 1);
            case "route":   // route <key> [ctrl] [alt] [shift] [typing]
                return win.RouteKey((VirtualKey)int.Parse(arg.Split(' ')[0]), arg.Contains("ctrl"), arg.Contains("alt"), arg.Contains("shift"), arg.Contains("typing") ? new TextBox() : arg.Contains("slider") ? new Slider() : null);
            case "hide": win.TestHide(); return "ok";
            case "show": win.BringToFront(); return "ok";
            case "settings": win.OpenSettings(); return "ok";
            case "ssearch": return (page as SettingsPage)?.TestSearch(arg);
            case "links":
                switch (arg)
                {
                    case "on": Settings.Current.OpenLinks = true; return LinkService.TurnOn() ?? "ok";
                    case "off": Settings.Current.OpenLinks = false; LinkService.TurnOff(); return "ok";
                    case "maintain": LinkService.Maintain(); return "ok";
                    case "remove": LinkService.Remove(); return "ok";
                    default: return new { registered = LinkService.IsRegistered, chosen = LinkService.IsChosen, mode = LinkService.Mode, browser = LinkService.BrowserId, browsers = LinkService.Browsers().Select(b => $"{b.Name}={b.Id}") };
                }
            case "linkbar": return win.TestLinkBar(arg);
            case "linkroute": return LinkService.RouteFor(arg);
            case "sstate": return (page as SettingsPage)?.TestSearch(null);
            case "mica": win.TestMica(); return $"{win.SystemBackdrop?.GetType().Name} supported={Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported()}";
            case "theme": Settings.Current.Theme = arg; win.ApplyTheme(); return "ok";
            case "set":
                var kv = arg.Split('=', 2);
                var prop = typeof(AppSettings).GetProperty(kv[0])!;
                prop.SetValue(Settings.Current, Convert.ChangeType(kv[1], prop.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
                return "ok";
            case "get": return typeof(AppSettings).GetProperty(arg)!.GetValue(Settings.Current);
            case "history": return LocalLibrary.History.Take(5).Select(h => new { h.Id, h.Position, h.Duration, h.Title });
            case "counts": return new { history = LocalLibrary.History.Count, later = LocalLibrary.WatchLater.Count };
            case "later": LocalLibrary.AddToWatchLater(new Models.VideoItem { Id = arg, Title = "t " + arg, Duration = "1:00" }); return "ok";
            case "import": _ = Import(arg); return "ok";
            case "player": return win.ActiveShell?.CurrentPage is { } pg ? PlayerOf(pg)?.TestState() : null;
            case "do": return PlayerOf(page!)?.TestDo(arg);
            case "page": return PageState(page);
            case "save": win.TestSave(); return "ok";
            case "hasscope": { var s = arg.Split('|'); return AuthService.HasScope(s[0], s[1]); }
            case "fakeauth": AuthService.Instance.TestSignIn(arg); return new { signedIn = AuthService.Instance.IsSignedIn, canComment = AuthService.Instance.CanComment };
            case "comments": return page is WatchPage w ? w.TestComments() : null;
            default: return new { error = "unknown " + line };
        }
    }

    static string? _import;
    static async Task Import(string path)
    {
        try { _import = null; _import = (await ((LibraryPage)App.MainWindow.ActiveShell!.CurrentPage!).TestImportAsync(path)).ToString(); }
        catch (Exception ex) { _import = ex.ToString(); }
    }

    static Controls.VideoPlayer? PlayerOf(TabPage p) => Find(p, "Player") as Controls.VideoPlayer;
    static object? Find(FrameworkElement p, string name) => p.FindName(name);

    static object PageState(TabPage? p)
    {
        if (p == null) return new { type = "none" };
        string? T(string n) => Find(p, n) switch { TextBlock t => t.Visibility == Visibility.Visible ? t.Text : null, ContentControl c => c.Visibility == Visibility.Visible ? c.Content?.ToString() : null, _ => null };
        int? N(string n) => Find(p, n) is ItemsControl i ? i.Items.Count : null;
        var first = new[] { "Feed", "Results", "Videos", "Channels", "Items", "SideList" }.Select(n => Find(p, n)).OfType<ItemsControl>().FirstOrDefault();
        return new
        {
            type = p.GetType().Name, p.Route,
            error = Find(p, "ErrorBar") is InfoBar { IsOpen: true } bar ? bar.Message : null,
            loading = Find(p, "LoadingRing") is ProgressRing { IsActive: true },
            empty = T("EmptyText"), title = T("TitleText"), name = T("NameText"), meta = T("MetaText"), channel = T("ChannelName"),
            items = first?.Items.Count, sample = first?.Items.OfType<Models.CardItem>().Take(2).Select(c => c.Title),
            comments = N("CommentsList"), commentsStatus = T("CommentsStatus"), commentsHeader = T("CommentsHeader"),
            moreComments = Find(p, "MoreComments") is UIElement { Visibility: Visibility.Visible },
            queue = N("QueueList"), chapters = (Find(p, "ChapterChips") as Panel)?.Children.Count, chat = N("ChatList"),
            mode = App.MainWindow.Mode.ToString(), import = _import,
        };
    }
}
#endif
