using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using YouTubeApp.Controls;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

/// <summary>Everything you can change in FluentTube, in one place (Ctrl+, or account menu → Settings).</summary>
public sealed partial class SettingsPage : TabPage, IKeyHandler
{
    static AppSettings S => Settings.Current;

    readonly List<(string Name, FrameworkElement Header)> _sections = new();
    readonly List<Action> _refreshers = new();   // update counts/status without rebuilding the page
    readonly List<Item> _items = new();          // what the search looks through, in page order
    FrameworkElement? _jump;
    StackPanel? _nothing;
    TextBlock? _nothingText;
    TextBlock? _captionPreview;
    Border? _captionPreviewBox;

    public SettingsPage()
    {
        InitializeComponent();
        AuthService.Instance.StateChanged += OnAuthChanged;
        NotificationService.Changed += OnNotificationsChanged;
    }

    protected override Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Settings", Glyph(""));
        Build();
        return Task.CompletedTask;
    }

    protected override void OnResumed() { base.OnResumed(); Refresh(); }
    // settings can also change elsewhere (player menus, keys), so show what they are now
    public override void OnTabActivated() => Rebuild();

    protected override void Cleanup()
    {
        AuthService.Instance.StateChanged -= OnAuthChanged;
        NotificationService.Changed -= OnNotificationsChanged;
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Rebuild);

    void Rebuild()
    {
        var offset = Scroller.VerticalOffset;
        Build();
        Scroller.UpdateLayout();
        Scroller.ChangeView(null, offset, null, disableAnimation: true);
    }

    /// <summary>
    /// The same fixed width for the title row and the list. (Left to MaxWidth, the list would be centred by whatever it
    /// happens to contain, and slide sideways while searching.)
    /// </summary>
    void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Header.Width = Body.Width = Math.Min(1000, e.NewSize.Width);
        SearchBox.Width = Math.Clamp(Header.Width - 64 - 150, 120, 340);
    }

    // ================= search =================

    /// <summary>One thing on the page. Without a title it's an extra (a note, a preview): hidden while searching.</summary>
    sealed record Item(FrameworkElement Element, string Section, string? Title);

    public bool HandleKey(Windows.System.VirtualKey key, bool shift) => false;

    public bool HandleCtrlKey(Windows.System.VirtualKey key)
    {
        if (key != Windows.System.VirtualKey.F) return false;
        SearchBox.Focus(FocusState.Keyboard);
        return true;
    }

    void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Filter(scrollToTop: true);

    void SearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || SearchBox.Text.Length == 0) return;
        SearchBox.Text = "";
        e.Handled = true;
    }

    /// <summary>Shows only what matches the search box, under its section; everything when it's empty.</summary>
    void Filter(bool scrollToTop = false)
    {
        var query = SearchBox.Text.Trim();
        var searching = query.Length > 0;
        var found = new HashSet<string>();
        foreach (var item in _items)
        {
            var show = !searching || (item.Title != null && SettingsSearch.Matches(query, item.Title, item.Section + " " + TextIn(item.Element)));
            item.Element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show && item.Title != null) found.Add(item.Section);
            if (item.Element is Expander expander) expander.IsExpanded = searching && show;
        }
        foreach (var (name, header) in _sections) header.Visibility = !searching || found.Contains(name) ? Visibility.Visible : Visibility.Collapsed;
        if (_jump != null) _jump.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        if (_nothing != null && _nothingText != null)
        {
            _nothing.Visibility = searching && found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _nothingText.Text = $"No settings match \"{query}\".";
        }
        if (scrollToTop) Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>All the words on a card: its texts, its buttons and the choices in its dropdown.</summary>
    static string TextIn(object? element) => element switch
    {
        TextBlock t => t.Text,
        Expander e => TextIn(e.Content),
        ComboBox c => string.Join(' ', c.Items.OfType<string>()),
        ToggleSwitch => "",
        Border b => TextIn(b.Child),
        Panel p => string.Join(' ', p.Children.Select(c => TextIn(c))),
        ContentControl c => c.Content as string ?? TextIn(c.Content),
        _ => "",
    };

    string CurrentSection => _sections.Count > 0 ? _sections[^1].Name : "";

    /// <summary>Adds something to the page and to what the search knows about.</summary>
    void AddItem(FrameworkElement element, string? title = null)
    {
        Body.Children.Add(element);
        _items.Add(new Item(element, CurrentSection, title));
    }

    void OnNotificationsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    void Refresh() { foreach (var r in _refreshers) r(); }

    // ================= layout =================

    void Build()
    {
        Body.Children.Clear();
        _sections.Clear();
        _refreshers.Clear();
        _items.Clear();

        var jump = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(-10, 0, 0, 0) };
        Body.Children.Add(_jump = new ScrollViewer
        {
            Content = jump,
            HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });

        _nothingText = new TextBlock { FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var tryThis = Description("Try another word, like theme, captions, notifications or tray.");
        tryThis.HorizontalAlignment = HorizontalAlignment.Center;
        var clear = Btn("Show all settings", () => { SearchBox.Text = ""; SearchBox.Focus(FocusState.Programmatic); });
        clear.HorizontalAlignment = HorizontalAlignment.Center;
        _nothing = new StackPanel { Spacing = 10, Margin = new Thickness(0, 72, 0, 0), Visibility = Visibility.Collapsed };
        _nothing.Children.Add(_nothingText);
        _nothing.Children.Add(tryThis);
        _nothing.Children.Add(clear);
        Body.Children.Add(_nothing);

        BuildAppearance();
        BuildPlayback();
        BuildCaptions();
        BuildNotifications();
        BuildStartup();
        BuildLinks();
        BuildPrivacy();
        BuildAccount();
        BuildUpdates();
        BuildAbout();

        foreach (var (name, header) in _sections)
        {
            var link = new HyperlinkButton { Content = name, Padding = new Thickness(10, 4, 10, 4) };
            link.Click += (_, _) => header.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, VerticalOffset = -12, AnimationDesired = true });
            jump.Children.Add(link);
        }
        Refresh();
        Filter();   // a rebuild (signing in, coming back to the tab) keeps the search
    }

    void Section(string name)
    {
        var header = new TextBlock { Text = name, Style = (Style)Resources["SettingsSectionHeader"] };
        Body.Children.Add(header);
        _sections.Add((name, header));
    }

    /// <summary>One setting: icon, title, description on the left and its control on the right.</summary>
    Border Card(string glyph, string title, string? description, UIElement? control, UIElement? below = null)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (description != null) text.Children.Add(Description(description));
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        if (control is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Center;
            fe.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(fe, 2);
            grid.Children.Add(fe);
        }

        UIElement content = grid;
        if (below != null)
        {
            var stack = new StackPanel { Spacing = 12 };
            stack.Children.Add(grid);
            if (below is FrameworkElement b) b.Margin = new Thickness(40, 0, 0, 0);
            stack.Children.Add(below);
            content = stack;
        }
        var card = new Border { Style = (Style)Resources["SettingsCard"], Child = content };
        AddItem(card, title);
        return card;
    }

    TextBlock Description(string text) => new() { Text = text, Style = (Style)Resources["SettingsDescription"] };

    /// <summary>A description line whose text is recomputed whenever the page refreshes.</summary>
    TextBlock Live(Func<string> text)
    {
        var t = Description("");
        _refreshers.Add(() => t.Text = text());
        return t;
    }

    void Note(string text) => AddItem(new TextBlock
    {
        Text = text, Style = (Style)Resources["SettingsDescription"], Margin = new Thickness(4, 4, 0, 0),
    });

    static ComboBox Combo<T>((string Label, T Value)[] options, T current, Action<T> set)
    {
        var box = new ComboBox { MinWidth = 210 };
        foreach (var o in options) box.Items.Add(o.Label);
        box.SelectedIndex = Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.Value, current));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex < 0) return;
            set(options[box.SelectedIndex].Value);
            Settings.Save();
        };
        return box;
    }

    static ToggleSwitch Toggle(bool on, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = on, MinWidth = 0, OnContent = "On", OffContent = "Off" };
        t.Toggled += (_, _) => { set(t.IsOn); Settings.Save(); };
        return t;
    }

    static Button Btn(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text, MinWidth = 110 };
        if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click += (_, _) => click();
        return b;
    }

    static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    async Task<bool> ConfirmAsync(string title, string text, string action)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            Title = title, Content = text,
            PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    static async void Launch(string uri) => await Windows.System.Launcher.LaunchUriAsync(new Uri(uri));

    // ================= sections =================

    void BuildAppearance()
    {
        Section("Appearance");
        Card("", "App theme", "Light, dark, or the same as Windows.",
            Combo([("Use Windows setting", "system"), ("Light", "light"), ("Dark", "dark")], S.Theme,
                v => { S.Theme = v; App.MainWindow.ApplyTheme(); }));
        Card("", "Ambient light", "A glow in the video's colours around the player, changing with every frame. Flashing videos make it flash too. It's off while Windows' animation effects are off.",
            Combo([("Off", 0), ("Soft", 1), ("Normal", 2), ("Strong", 3)], S.Ambient, v => S.Ambient = v));
        Card("", "Home opens on", "The section you see first on the Home page.",
            Combo([("For you", 0), ("Subscriptions", 1), ("Trending", 2)], S.HomeTab, v => S.HomeTab = v));
        Card("", "Search suggestions", "Suggest searches from YouTube while you type in the search box.",
            Toggle(S.SearchSuggestions, v => S.SearchSuggestions = v));
    }

    void BuildPlayback()
    {
        Section("Playback");
        Card("", "Default video quality", "Videos start at this quality or the closest one below it. Change it for one video in the player's gear menu.",
            Combo([("2160p (4K)", 2160), ("1440p", 1440), ("1080p", 1080), ("720p", 720), ("480p", 480), ("360p", 360)],
                S.PreferredQuality, v => S.PreferredQuality = v));
        Card("", "Default playback speed", "The speed every video starts at. Shift+< and Shift+> change it while watching.",
            Combo([("0.25x", 0.25), ("0.5x", 0.5), ("0.75x", 0.75), ("Normal", 1.0), ("1.25x", 1.25), ("1.5x", 1.5), ("1.75x", 1.75), ("2x", 2.0)],
                S.DefaultSpeed, v => S.DefaultSpeed = v));
        (string, string)[] audio =
        [
            ("Original language", AudioLanguage.Original), ("English", "en"), ("Hindi", "hi"), ("Urdu", "ur"), ("Bengali", "bn"), ("Punjabi", "pa"),
            ("Tamil", "ta"), ("Telugu", "te"), ("Malayalam", "ml"), ("Spanish", "es"), ("French", "fr"), ("German", "de"), ("Portuguese", "pt"),
            ("Italian", "it"), ("Russian", "ru"), ("Turkish", "tr"), ("Arabic", "ar"), ("Indonesian", "id"), ("Japanese", "ja"), ("Korean", "ko"), ("Chinese", "zh"),
        ];
        if (!audio.Any(l => l.Item2 == S.AudioLanguage)) audio = [.. audio, (S.AudioLanguage, S.AudioLanguage)];
        Card("", "Audio language", "For dubbed videos. If a video doesn't have this language, it plays in its original one. The globe button in the player changes it for one video.",
            Combo(audio, S.AudioLanguage, v => S.AudioLanguage = v));
        Card("", "Autoplay", "Play the next video when one ends (Up next, or the next one in a playlist).",
            Toggle(S.Autoplay, v => S.Autoplay = v));
        Card("", "Resume where you left off", "Videos you've partly watched start from where you stopped.",
            Toggle(S.ResumePlayback, v => S.ResumePlayback = v));
        Card("", "Theater mode", "A wider player with the details and Up next below it. Press T on a video to switch.",
            Toggle(S.TheaterMode, v => S.TheaterMode = v));
    }

    void BuildCaptions()
    {
        Section("Captions");
        Card("", "Show captions automatically", "Turn captions on for every video that has them. C turns them on or off while watching.",
            Toggle(S.CaptionsEnabled, v => S.CaptionsEnabled = v));

        (string, string)[] langs =
        [
            ("English", "en"), ("Hindi", "hi"), ("Urdu", "ur"), ("Bengali", "bn"), ("Spanish", "es"), ("French", "fr"),
            ("German", "de"), ("Portuguese", "pt"), ("Italian", "it"), ("Russian", "ru"), ("Turkish", "tr"), ("Arabic", "ar"),
            ("Indonesian", "id"), ("Japanese", "ja"), ("Korean", "ko"), ("Chinese", "zh"),
        ];
        if (!langs.Any(l => l.Item2 == S.CaptionLanguage)) langs = [.. langs, (S.CaptionLanguage, S.CaptionLanguage)];
        Card("", "Caption language", "Captions in this language are chosen when a video has them. Other languages can be auto-translated in the gear menu.",
            Combo(langs, S.CaptionLanguage, v => S.CaptionLanguage = v));

        Card("", "Caption size", "+ and - change it while watching.",
            Combo([("Small", 0.75), ("Normal", 1.0), ("Large", 1.25), ("Extra large", 1.5)], S.CaptionScale,
                v => { S.CaptionScale = v; VideoPlayer.NotifyCaptionStyleChanged(); UpdateCaptionPreview(); }));
        Card("", "Lines shown", "How many lines of captions stay on screen at once. Earlier lines stay above the newest one.",
            Combo([("1 line", 1), ("2 lines", 2), ("3 lines", 3)], S.CaptionLines,
                v => { S.CaptionLines = v; VideoPlayer.NotifyCaptionStyleChanged(); UpdateCaptionPreview(); }));

        // what it'll look like, on a video-ish background
        _captionPreview = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _captionPreviewBox = new Border { Style = (Style)Resources["PreviewCaption"], Child = _captionPreview };
        var screen = new Grid
        {
            Height = 170, CornerRadius = new CornerRadius(6),
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0x3A, 0x4A, 0x6B), Offset = 0 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0x1B, 0x1F, 0x2A), Offset = 1 },
                },
            },
        };
        screen.Children.Add(new TextBlock
        {
            Text = "Preview", Margin = new Thickness(12, 8, 0, 0), FontSize = 12,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 255, 255, 255)),
        });
        screen.Children.Add(_captionPreviewBox);
        AddItem(new Border { Style = (Style)Resources["SettingsCard"], Child = screen, Padding = new Thickness(8) });
        UpdateCaptionPreview();
    }

    void UpdateCaptionPreview()
    {
        if (_captionPreview == null || _captionPreviewBox == null) return;
        string[] sample = ["so we took the long way around the lake", "and that's when we saw it for the first time", "honestly, I still can't believe it"];
        var lines = Math.Clamp(S.CaptionLines, 1, 3);
        _captionPreview.Text = string.Join("\n", sample.Skip(3 - lines));
        _captionPreview.FontSize = 16 * Math.Clamp(S.CaptionScale, 0.5, 2.0);   // the player's size in a ~540p window
        _captionPreview.LineHeight = _captionPreview.FontSize * 1.3;
    }

    void BuildNotifications()
    {
        Section("Notifications");

        var blocked = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, Title = "Windows is blocking notifications" };
        blocked.ActionButton = Btn("Open Windows settings", () => Launch("ms-settings:notifications"));
        AddItem(blocked);
        _refreshers.Add(() =>
        {
            var reason = NotificationService.BlockedReason;
            blocked.Message = reason ?? "";
            blocked.IsOpen = reason != null && S.DesktopNotifications;
        });

        if (!AuthService.Instance.IsSignedIn)
        {
            var info = new InfoBar
            {
                Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true,
                Message = "Sign in to get notified when channels you subscribe to upload.",
            };
            info.ActionButton = Btn("Sign in", async () => await AuthUi.SignInAsync(XamlRoot));
            AddItem(info);
        }

        Card("", "Desktop notifications", "Show a Windows notification when a channel you subscribe to uploads. Click it to watch.",
            Toggle(S.DesktopNotifications, v => { S.DesktopNotifications = v; Refresh(); }));
        Card("", "Check for new uploads", "How often FluentTube looks at your subscriptions.",
            Combo([("Every 5 minutes", 5), ("Every 10 minutes", 10), ("Every 15 minutes", 15), ("Every 30 minutes", 30), ("Every hour", 60)],
                S.NotificationIntervalMinutes, v => { S.NotificationIntervalMinutes = v; NotificationService.ApplyInterval(); }));
        Card("", "Notification sound", "Play the Windows notification sound.",
            Toggle(S.NotificationSound, v => S.NotificationSound = v));
        Card("", "Unread count on the bell", "Show the red number on the bell in the toolbar.",
            Toggle(S.ShowBellBadge, v => { S.ShowBellBadge = v; NotificationService.RaiseChanged(); }));

        var test = Btn("Send a test", () =>
        {
            if (!NotificationService.ShowTest())
                _ = ConfirmAsync("Couldn't show a notification", NotificationService.BlockedReason ?? "Windows notifications aren't available.", "OK");
        });
        var checkNow = Btn("Check now", async () => await NotificationService.RefreshAsync());
        _refreshers.Add(() => checkNow.IsEnabled = AuthService.Instance.IsSignedIn && !NotificationService.IsChecking);
        Card("", "New uploads", null, Row(test, checkNow), Live(() =>
        {
            if (!AuthService.Instance.IsSignedIn) return "Not checking: you're not signed in.";
            if (NotificationService.IsChecking) return "Checking now…";
            var n = NotificationService.Items.Count;
            var when = NotificationService.LastChecked is { } t ? $"Last checked at {t.LocalDateTime:t}. " : "";
            return when + (n == 0 ? "No new uploads in the last week." : $"{n} upload{(n == 1 ? "" : "s")} from the last week under the bell.");
        }));
        var windowsSettings = new HyperlinkButton { Content = "Windows notification settings (Do not disturb, banners, lock screen)", Padding = new Thickness(4, 2, 4, 2) };
        windowsSettings.Click += (_, _) => Launch("ms-settings:notifications");
        AddItem(windowsSettings, "Windows notification settings");
        Note("Notifications arrive while FluentTube is running. To get them all day, turn on Start with Windows and Keep running in the background below.");
    }

    void BuildStartup()
    {
        Section("Startup and background");
        Card("", "Start with Windows", "Start FluentTube in the system tray when you sign in to Windows, so notifications arrive without opening it.",
            Toggle(StartupService.IsEnabled, StartupService.SetEnabled));
        Card("", "Keep running in the background", "Closing the window hides FluentTube to the system tray (by the clock). Click the tray icon to open it; right-click it to quit.",
            Toggle(S.RunInBackground, v => { S.RunInBackground = v; App.MainWindow.UpdateTray(); }));
        Card("", "Reopen your tabs", "Open the tabs you had last time, each where you left off.",
            Toggle(S.RestoreTabs, v => S.RestoreTabs = v));
    }

    /// <summary>Types in the search box (used when something else sends you here for one setting).</summary>
    public void Find(string query) => SearchBox.Text = query;

    void BuildLinks()
    {
        Section("Links");
        var busy = false;
        var toggle = new ToggleSwitch { IsOn = S.OpenLinks, MinWidth = 0, OnContent = "On", OffContent = "Off" };
        var windows = Btn("Choose in Windows", LinkService.OpenWindowsSettings, accent: true);
        _refreshers.Add(() => windows.Visibility = (S.OpenLinks ? !LinkService.IsWorking : LinkService.IsChosen) ? Visibility.Visible : Visibility.Collapsed);
        var status = Live(() => (S.OpenLinks, S.OpenLinks ? LinkService.IsWorking : LinkService.IsChosen) switch
        {
            (true, true) when LinkService.Mode == FluentTubeLink.LinkConfig.Browser => "Every link goes to your browser, because of the choice below.",
            (true, true) => "Working: YouTube links from other apps come to FluentTube, and every other link goes to your browser.",
            (true, false) => "One step left, and only you can do it: in Windows' Default apps, choose FluentTube for HTTP and HTTPS.",
            (false, true) => "Off: every link goes to your browser. Windows still passes links through FluentTube, so choose your browser there again when you can.",
            _ => "Off.",
        });
        toggle.Toggled += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            try
            {
                if (!toggle.IsOn)
                {
                    S.OpenLinks = false;
                    LinkService.TurnOff();
                }
                else if (await ConfirmAsync("Open YouTube links in FluentTube?",
                    "Windows can't give an app just the YouTube links, so FluentTube has to be chosen for all web links, like a browser. " +
                    "A small helper then opens YouTube links here and passes every other link to your browser. It keeps no record of your links.\n\n" +
                    "Next, Windows' Default apps opens: choose FluentTube for HTTP and HTTPS. Links you click inside your browser aren't affected.", "Continue"))
                {
                    if (LinkService.TurnOn() is { } problem)
                    {
                        toggle.IsOn = false;
                        await ConfirmAsync("That didn't work", problem, "OK");
                    }
                    else
                    {
                        S.OpenLinks = true;
                        LinkService.OpenWindowsSettings();
                    }
                }
                else toggle.IsOn = false;
                Settings.Save();
            }
            finally { busy = false; }
            Rebuild();
        };
        Card("\uE71B", "Open YouTube links in FluentTube", "YouTube links you click in WhatsApp, mail and other apps open here instead of in the browser.",
            Row(windows, toggle), status);
        if (!S.OpenLinks) return;

        Card("\uE8A7", "When you click a YouTube link", "Videos, Shorts, live streams, playlists, channels and searches. YouTube Music, Studio and anything else always open in your browser.",
            Combo([("Ask me", FluentTubeLink.LinkConfig.Ask), ("Always open in FluentTube", FluentTubeLink.LinkConfig.App), ("Always open in the browser", FluentTubeLink.LinkConfig.Browser)],
                LinkService.Mode, m => { LinkService.SetMode(m); Refresh(); }));
        var browsers = LinkService.Browsers();
        Card("\uE774", "Other links open in", "Your browser, for every link that isn't a YouTube link.",
            Combo(browsers.Select(b => (b.Name, b.Id)).ToArray(), LinkService.BrowserId, id => LinkService.SetBrowser(browsers.First(b => b.Id == id))));
    }

    void BuildPrivacy()
    {
        Section("History and privacy");
        Card("", "Pause watch history", "Videos you watch aren't added to your history or used for For you.",
            Toggle(S.PauseHistory, v => S.PauseHistory = v));

        var clearHistory = Btn("Clear", async () =>
        {
            if (await ConfirmAsync("Clear watch history?", "This removes your watch history and resume positions from this PC. It can't be undone.", "Clear"))
            { LocalLibrary.ClearHistory(); RecommendationService.Invalidate(); Refresh(); }
        });
        _refreshers.Add(() => clearHistory.IsEnabled = LocalLibrary.History.Count > 0);
        LiveCard("", "Watch history", () => $"{LocalLibrary.History.Count:N0} videos on this PC", clearHistory);

        var clearLater = Btn("Clear", async () =>
        {
            if (await ConfirmAsync("Clear Watch later?", "This empties your Watch later list on this PC. It can't be undone.", "Clear"))
            { LocalLibrary.ClearWatchLater(); Refresh(); }
        });
        _refreshers.Add(() => clearLater.IsEnabled = LocalLibrary.WatchLater.Count > 0);
        LiveCard("", "Watch later", () => $"{LocalLibrary.WatchLater.Count:N0} videos", clearLater);

        var reset = Btn("Reset", () => { LocalLibrary.ResetPrefs(); RecommendationService.Invalidate(); Refresh(); });
        _refreshers.Add(() => reset.IsEnabled = LocalLibrary.Prefs.NotInterested.Count + LocalLibrary.Prefs.BlockedChannels.Count > 0);
        LiveCard("", "\"Not interested\" choices", () =>
            {
                var p = LocalLibrary.Prefs;
                return p.NotInterested.Count + p.BlockedChannels.Count == 0
                    ? "Nothing hidden from For you. Right-click a video to hide it or its channel."
                    : $"{p.NotInterested.Count:N0} videos and {p.BlockedChannels.Count:N0} channels hidden from For you";
            }, reset);

        Card("", "Import from Google Takeout", "Bring in your YouTube watch history and Watch later from a takeout.google.com export.",
            Btn("Import…", () =>
            {
                Shell.Navigate(Routes.Library);
                (Shell.CurrentPage as LibraryPage)?.StartImport();
            }));
        Note("Your history, Watch later and recommendation choices are stored only on this PC.");
    }

    /// <summary>A card whose description is recomputed on every refresh (counts, sizes).</summary>
    Border LiveCard(string glyph, string title, Func<string> description, UIElement control)
    {
        var card = Card(glyph, title, null, control);
        if (card.Child is Grid g && g.Children[1] is StackPanel text) text.Children.Add(Live(description));
        return card;
    }

    void BuildAccount()
    {
        Section("Account");
        var auth = AuthService.Instance;
        if (auth.IsSignedIn)
        {
            var acc = auth.Account;
            var card = Card("", acc?.Name ?? "Signed in", "Signed in with Google. FluentTube stays signed in until you sign out.",
                Btn("Sign out", async () =>
                {
                    if (await ConfirmAsync("Sign out?", "You can sign in again any time.", "Sign out")) await auth.SignOutAsync();
                }));
            // show the account picture instead of the generic icon
            if (card.Child is Grid g && g.Children[0] is FontIcon icon)
            {
                g.ColumnDefinitions[0].Width = new GridLength(40);
                g.Children.Remove(icon);
                g.Children.Insert(0, new PersonPicture
                {
                    Width = 40, Height = 40, DisplayName = acc?.Name ?? "",
                    ProfilePicture = acc?.Avatar is { } u ? new BitmapImage(u) { DecodePixelWidth = 40 } : null,
                });
            }
            if (acc?.ChannelId is { } cid)
                Card("", "Your channel", null, Btn("Open", () => Shell.Navigate(Routes.Channel(cid))));
            if (!auth.CanComment)
                Card("", "Posting comments",
                    "Your sign-in doesn't include permission for comments, so you can read them but not post. Google asks once, in your browser; you stay signed in if you cancel.",
                    Btn("Allow…", async () => await AuthUi.AllowCommentsAsync(XamlRoot)));
        }
        else
        {
            Card("", "Not signed in", "Sign in to see your subscriptions, liked videos and playlists, and to like, subscribe and comment.",
                Btn("Sign in with Google", async () => await AuthUi.SignInAsync(XamlRoot), accent: true));
        }
        Card("", "Google API credentials",
            "The Google Cloud OAuth client FluentTube signs in with, stored encrypted on this PC. If your Google Cloud app is still in Testing, Google signs you out every 7 days: publish it under Google Auth Platform → Audience to stay signed in.",
            Btn("Change…", async () => await AuthUi.ShowSetupAsync(XamlRoot)));
    }

    void BuildUpdates()
    {
        Section("Updates");
        var check = Btn("Check for updates", () => { });
        var restart = Btn("Restart now", UpdateService.RestartNow, accent: true);
        var status = Description("");
        void Show(UpdateResult? result)
        {
            restart.Visibility = UpdateService.ReadyVersion != null ? Visibility.Visible : Visibility.Collapsed;
            check.Visibility = UpdateService.ReadyVersion != null || !UpdateService.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
            status.Text = UpdateService.ReadyVersion is { } ready
                ? $"Version {ready} has downloaded. It installs when you close FluentTube, or restart now."
                : !UpdateService.IsInstalled ? "This copy wasn't installed with the installer, so it doesn't update itself."
                : result switch
                {
                    UpdateResult.UpToDate => "You're up to date.",
                    UpdateResult.Failed => "Couldn't reach GitHub to check for updates. " + (UpdateService.LastError ?? ""),
                    _ => UpdateService.LastChecked is { } t ? $"Last checked at {t.LocalDateTime:t}." : "Updates come from the project's GitHub releases.",
                };
        }
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            status.Text = "Checking…";
            var r = await UpdateService.CheckAsync();
            check.IsEnabled = true;
            Show(r);
            if (r == UpdateResult.Ready && UpdateService.ReadyVersion is { } v) App.MainWindow.ShowUpdateReady(v);
        };
        Show(null);
        Card("", $"FluentTube {UpdateService.CurrentVersion}", null, Row(check, restart), status);
        Card("", "Download updates automatically", "Check GitHub when FluentTube starts, download new versions in the background and install them when you close it.",
            Toggle(S.AutoUpdate, v => S.AutoUpdate = v));
    }

    void BuildAbout()
    {
        Section("About");
        Card("", "FluentTube", "A native Windows YouTube app with browser-style tabs. Independent open-source project, not affiliated with YouTube or Google.",
            new HyperlinkButton { Content = "Source code on GitHub", NavigateUri = new Uri(UpdateService.RepoUrl) });

        LiveCard("", "Your data", () => $"{Settings.DataDir} · {FolderSize(Settings.DataDir)}", Row(
            Btn("Open folder", async () => await Windows.System.Launcher.LaunchFolderPathAsync(Settings.DataDir)),
            Btn("Open log", () =>
            {
                var log = Path.Combine(Settings.DataDir, "log.txt");
                if (File.Exists(log)) _ = Windows.System.Launcher.LaunchUriAsync(new Uri(log));
            })));

        var shortcuts = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
        shortcuts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        shortcuts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        (string Keys, string What)[] keys =
        [
            ("Ctrl+T / Ctrl+W", "New tab / close tab"),
            ("Ctrl+Tab, Ctrl+1…9", "Switch tabs"),
            ("Ctrl+L", "Search or paste a link"),
            ("Ctrl+,", "Settings"),
            ("Ctrl+F", "Search settings (on the Settings page)"),
            ("Alt+← / Alt+→", "Back / forward"),
            ("Space or K", "Play / pause"),
            ("J / L, ← / →", "Back or forward 10 s / 5 s"),
            ("Ctrl+← / Ctrl+→", "Previous / next chapter"),
            ("0–9", "Jump to 0–90% of the video"),
            (", / .", "Frame step (while paused)"),
            ("Shift+< / Shift+>", "Slower / faster"),
            ("C, + / -", "Captions on/off, bigger / smaller"),
            ("M", "Mute"),
            ("T / I / F", "Theater / miniplayer / full screen"),
            ("Shift+N / Shift+P", "Next / previous video"),
            ("F5", "Refresh"),
        ];
        for (var i = 0; i < keys.Length; i++)
        {
            shortcuts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = keys[i].Keys, FontWeight = FontWeights.SemiBold };
            var w = Description(keys[i].What);
            w.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(k, i);
            Grid.SetRow(w, i);
            Grid.SetColumn(w, 1);
            shortcuts.Children.Add(k);
            shortcuts.Children.Add(w);
        }
        AddItem(new Expander
        {
            Header = "Keyboard shortcuts",
            Content = shortcuts,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        }, "Keyboard shortcuts");
    }

#if TESTHOOKS
    public object TestSearch(string? query)
    {
        if (query != null) SearchBox.Text = query;
        UpdateLayout();
        Filter();
        return new
        {
            shown = _items.Where(i => i.Title != null && i.Element.Visibility == Visibility.Visible).Select(i => i.Title),
            extras = _items.Count(i => i.Title == null && i.Element.Visibility == Visibility.Visible),
            sections = _sections.Where(s => s.Header.Visibility == Visibility.Visible).Select(s => s.Name),
            nothing = _nothing?.Visibility == Visibility.Visible ? _nothingText?.Text : null, jump = _jump?.Visibility == Visibility.Visible,
            text = SearchBox.Text, offset = Scroller.VerticalOffset, focused = SearchBox.FocusState.ToString(),
            orphans = SettingsSearch.KnownTitles.Where(k => _items.All(i => i.Title != k)),
        };
    }
#endif

    static string FolderSize(string dir)
    {
        try
        {
            var bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            return bytes < 1024 * 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes / 1024.0 / 1024.0:0.0} MB";
        }
        catch { return "?"; }
    }
}
