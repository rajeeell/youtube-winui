using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using YouTubeApp.Models;
using YouTubeApp.Pages;
using YouTubeApp.Services;

namespace YouTubeApp;

public enum WindowMode { Normal, Fullscreen, Mini }

public sealed partial class MainWindow : Window
{
    public WindowMode Mode { get; private set; }
    public bool IsFullscreen => Mode == WindowMode.Fullscreen;
    public event EventHandler? ModeChanged;
    SizeInt32? _sizeBeforeMini;

    public MainWindow()
    {
        App.MainWindow = this;
        InitializeComponent();
        Title = "FluentTube";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));

        // Tabs live in the title bar, like a browser.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        ApplyTheme();
        RestoreWindowPlacement();
        RestoreTabs();

        _tray = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(this), Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"), "FluentTube");
        _tray.OpenRequested += () => DispatcherQueue.TryEnqueue(BringToFront);
        _tray.QuitRequested += () => DispatcherQueue.TryEnqueue(Quit);
        UpdateTray();

        AppWindow.Closing += (_, e) =>
        {
            if (Settings.Current.RunInBackground && !_quitting)
            {
                // keep running in the tray so notifications still arrive
                e.Cancel = true;
                HideToTray();
                return;
            }
            Shutdown();
        };
        RootGrid.Loaded += (_, _) => UpdateCaptionInset();
        RootGrid.SizeChanged += (_, _) => UpdateCaptionInset();

        RootGrid.PreviewKeyDown += RootGrid_PreviewKeyDown;
        // when the window comes to the front with nothing focused, give the video keyboard focus
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated || RootGrid.XamlRoot == null) return;
            if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is null or ScrollViewer)
                (ActiveShell?.CurrentPage as WatchPage)?.FocusPlayer(fromClick: false);
        };
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_PointerPressed), true);
        RegisterShortcuts();
    }

    // ---------- theme ----------

    /// <summary>Applies Settings.Theme (system / light / dark) to the whole window, title-bar buttons included.</summary>
    public void ApplyTheme()
    {
        var theme = Settings.Current.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        RootGrid.RequestedTheme = theme;
        var tb = AppWindow.TitleBar;
        Windows.UI.Color? fg = theme switch { ElementTheme.Light => Colors.Black, ElementTheme.Dark => Colors.White, _ => null };
        tb.ButtonForegroundColor = fg;
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedForegroundColor = fg;
        tb.ButtonHoverBackgroundColor = theme switch
        {
            ElementTheme.Light => Windows.UI.Color.FromArgb(0x18, 0, 0, 0),
            ElementTheme.Dark => Windows.UI.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
            _ => null,
        };
    }

    // ---------- system tray ----------

    readonly TrayIcon _tray;
    bool _quitting, _shutDown;

    /// <summary>True while the window is hidden to the system tray (nothing should play then).</summary>
    public bool IsHiddenToTray { get; private set; }

    /// <summary>Someone could be looking at it: not hidden to the tray, not minimized.</summary>
    public bool IsOnScreen => !IsHiddenToTray && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    /// <summary>The tray icon shows while FluentTube keeps running in the background, or while it's hidden.</summary>
    public void UpdateTray() => _tray.Visible = Settings.Current.RunInBackground || IsHiddenToTray;

    /// <summary>Started by Windows at sign-in: stay in the tray until opened.</summary>
    public void StartHidden()
    {
        IsHiddenToTray = true;
        UpdateTray();
    }

    void HideToTray()
    {
        SaveSession();
        if (Mode != WindowMode.Normal) SetMode(WindowMode.Normal);
        foreach (var shell in ContentHost.Children.OfType<TabShell>()) shell.CurrentPage?.PauseMedia();
        AppWindow.Hide();
        IsHiddenToTray = true;
        UpdateTray();
        if (!Settings.Current.BackgroundTipShown)
        {
            Settings.Current.BackgroundTipShown = true;
            Settings.Save();
            NotificationService.ShowInfo("FluentTube is still running",
                "It stays in the system tray so new-upload notifications keep arriving. Right-click the tray icon to quit.");
        }
    }

    /// <summary>Quit for real, even when "keep running in the background" is on.</summary>
    public void Quit()
    {
        _quitting = true;
        Shutdown();
        Close();
        Application.Current.Exit();
    }

    void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        SaveSession();
        NotificationService.Stop();
        _tray.Dispose();
    }

    // ---------- settings ----------

    /// <summary>Opens Settings in its own tab, or switches to it if it's already open.</summary>
    public void OpenSettings()
    {
        var existing = Tabs.TabItems.OfType<TabViewItem>().FirstOrDefault(t => (t.Tag as TabShell)?.CurrentRoute == Routes.Settings);
        if (existing != null) Tabs.SelectedItem = existing;
        else OpenTab(Routes.Settings, select: true, nextToCurrent: true);
    }

    // ---------- links from other apps ----------

    /// <summary>Opens a link that came from another app: in a new tab, or in the browser if it's nothing FluentTube shows.</summary>
    public void OpenLink(string link)
    {
        if (LinkService.RouteFor(link) is { } route)
        {
            OpenTab(route);
            BringToFront();
        }
        else LinkService.OpenInBrowser(link);
    }

    /// <summary>Only made when it's shown, which is once ever, so no other start pays for it.</summary>
    InfoBar? _linkBar;

    /// <summary>Mentions once that FluentTube can open links from other apps.</summary>
    public void OfferLinks()
    {
        if (Settings.Current.LinkTipShown || Settings.Current.OpenLinks || IsHiddenToTray) return;
        var setUp = new Button { Content = "Set up" };
        setUp.Click += SetUpLinks_Click;
        _linkBar = new InfoBar
        {
            Severity = InfoBarSeverity.Informational,
            Title = "Open YouTube links here?",
            Message = "FluentTube can open YouTube links from WhatsApp, mail and other apps.",
            ActionButton = setUp,
            IsOpen = true,
        };
        Bars.Children.Insert(0, _linkBar);
        Settings.Current.LinkTipShown = true;
        Settings.Save();
    }

    void SetUpLinks_Click(object sender, RoutedEventArgs e)
    {
        if (_linkBar != null) _linkBar.IsOpen = false;
        OpenSettings();
        // once the page is there, show just these settings
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => (ActiveShell?.CurrentPage as SettingsPage)?.Find("links"));
    }

    public void ShowUpdateReady(string version)
    {
        UpdateBar.Message = $"FluentTube {version} has downloaded. It installs when you close the app, or restart now.";
        UpdateBar.IsOpen = true;
    }

    void RestartForUpdate_Click(object sender, RoutedEventArgs e)
    {
        SaveSession();
        UpdateService.RestartNow();
    }

#if TESTHOOKS
    public Microsoft.UI.Xaml.Controls.TabView TestTabs => Tabs;
    public void TestHide() => HideToTray();
    public object TestLinkBar(string action)
    {
        if (action == "setup") SetUpLinks_Click(this, new RoutedEventArgs());

        return new { open = _linkBar?.IsOpen == true, shown = Settings.Current.LinkTipShown };
    }
    /// <summary>Windows turns Mica off in windows that aren't focused; this keeps it on so it can be captured.</summary>
    public void TestMica() => SystemBackdrop = new ActiveMica();
    sealed class ActiveMica : Microsoft.UI.Xaml.Media.SystemBackdrop
    {
        Microsoft.UI.Composition.SystemBackdrops.MicaController? _mica;
        protected override void OnTargetConnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target, XamlRoot root)
        {
            base.OnTargetConnected(target, root);
            _mica = new() { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base };
            var theme = (root.Content as FrameworkElement)?.ActualTheme == ElementTheme.Light
                ? Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Light : Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Dark;
            _mica.SetSystemBackdropConfiguration(new() { IsInputActive = true, Theme = theme });
            _mica.AddSystemBackdropTarget(target);
        }
        protected override void OnDefaultSystemBackdropConfigurationChanged(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target, XamlRoot root) { }
        protected override void OnTargetDisconnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target)
        {
            base.OnTargetDisconnected(target);
            _mica?.Dispose();
        }
    }
    public void TestSave() => SaveSession();
#endif

    public TabShell? ActiveShell => (Tabs.SelectedItem as TabViewItem)?.Tag as TabShell;

    // ---------- tabs ----------

    public void OpenTab(string route, bool select = true, bool nextToCurrent = false)
    {
        var item = new TabViewItem
        {
            Header = "New tab",
            IconSource = new FontIconSource { Glyph = "" },
        };
        var shell = new TabShell(item, route) { Visibility = Visibility.Collapsed };
        item.Tag = shell;
        item.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsMiddleButtonPressed) { CloseTab(item); e.Handled = true; }
        }), true);

        ContentHost.Children.Add(shell);
        var index = Tabs.TabItems.Count;
        if (nextToCurrent && Tabs.SelectedIndex >= 0)
        {
            index = Tabs.SelectedIndex + 1;
            // keep tabs opened from the same parent in order (browser behaviour)
            while (index < Tabs.TabItems.Count && (Tabs.TabItems[index] as TabViewItem)?.Tag is TabShell { OpenedInBackground: true }) index++;
            shell.OpenedInBackground = !select;
        }
        Tabs.TabItems.Insert(index, item);
        if (select || Tabs.SelectedItem == null) Tabs.SelectedItem = item;
        if (select) _selectOnLoad = item;
    }

    TabViewItem? _selectOnLoad;

    public void CloseTab(TabViewItem item)
    {
        if (item.Tag is not TabShell shell) return;
        var idx = Tabs.TabItems.IndexOf(item);
        if (ReferenceEquals(Tabs.SelectedItem, item) && Tabs.TabItems.Count > 1)
            Tabs.SelectedIndex = idx + 1 < Tabs.TabItems.Count ? idx + 1 : idx - 1;
        shell.Close();
        ContentHost.Children.Remove(shell);
        Tabs.TabItems.Remove(item);
        if (Tabs.TabItems.Count == 0) OpenTab(Routes.Home);
    }

    void Tabs_AddTabButtonClick(TabView sender, object args)
    {
        OpenTab(Routes.Home);
        DispatcherQueue.TryEnqueue(() => ActiveShell?.FocusSearch());
    }

    void Tabs_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args) => CloseTab(args.Tab);

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Mode != WindowMode.Normal) SetMode(WindowMode.Normal);
        var active = ActiveShell;
        foreach (var child in ContentHost.Children)
            child.Visibility = child == active ? Visibility.Visible : Visibility.Collapsed;
        if (active != null)
        {
            active.OpenedInBackground = false;
            foreach (var t in Tabs.TabItems.OfType<TabViewItem>())
                if (t.Tag is TabShell s) s.OpenedInBackground = false;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsHiddenToTray) return;
                active.CurrentPage?.OnTabActivated();
                (active.CurrentPage as WatchPage)?.FocusPlayer(fromClick: false);
            });
        }
    }

    void SelectRelative(int delta)
    {
        var n = Tabs.TabItems.Count;
        if (n > 1) Tabs.SelectedIndex = ((Tabs.SelectedIndex + delta) % n + n) % n;
    }

    // ---------- fullscreen ----------

    public void SetFullscreen(bool on) => SetMode(on ? WindowMode.Fullscreen : WindowMode.Normal);

    /// <summary>Normal window, full screen, or miniplayer (small always-on-top window showing just the video).</summary>
    public void SetMode(WindowMode mode, string? miniTitle = null)
    {
        if (mode == Mode) return;
        var previous = Mode;
        Mode = mode;
        switch (mode)
        {
            case WindowMode.Fullscreen:
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                break;
            case WindowMode.Mini:
                if (previous == WindowMode.Normal) _sizeBeforeMini = AppWindow.Size;
                AppWindow.SetPresenter(AppWindowPresenterKind.CompactOverlay);
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                AppWindow.Resize(new SizeInt32((int)(480 * scale), (int)((270 + 32) * scale)));
                break;
            default:
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                if (previous == WindowMode.Mini && _sizeBeforeMini is { } s) AppWindow.Resize(s);
                break;
        }
        var normal = mode == WindowMode.Normal;
        // Mica only behind the normal window: around a full-screen or mini video it's black
        RootGrid.Background = normal ? null : new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Black);
        Tabs.Visibility = normal ? Visibility.Visible : Visibility.Collapsed;
        MiniBar.Visibility = mode == WindowMode.Mini ? Visibility.Visible : Visibility.Collapsed;
        MiniTitle.Text = miniTitle ?? "";
        SetTitleBar(mode == WindowMode.Mini ? MiniBar : DragRegion);
        foreach (var sh in ContentHost.Children.OfType<TabShell>()) sh.SetChromeVisible(normal);
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void BringToFront()
    {
        if (IsHiddenToTray)
        {
            IsHiddenToTray = false;
            AppWindow.Show();
            UpdateTray();
            DispatcherQueue.TryEnqueue(() => ActiveShell?.CurrentPage?.OnTabActivated()); // start the video that waited
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        AppWindow.MoveInZOrderAtTop();
        Activate();
    }

    void UpdateCaptionInset()
    {
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        DragRegion.MinWidth = Math.Max(120, AppWindow.TitleBar.RightInset / scale + 60);
    }

    // ---------- keyboard & mouse ----------

    void RegisterShortcuts()
    {
        void Add(VirtualKey key, VirtualKeyModifiers mods, Action action)
        {
            var acc = new KeyboardAccelerator { Key = key, Modifiers = mods };
            acc.Invoked += (_, e) => { action(); e.Handled = true; };
            RootGrid.KeyboardAccelerators.Add(acc);
        }
        const VirtualKeyModifiers Ctrl = VirtualKeyModifiers.Control;
        Add(VirtualKey.T, Ctrl, () => Tabs_AddTabButtonClick(Tabs, EventArgs.Empty));
        Add(VirtualKey.W, Ctrl, () => { if (Tabs.SelectedItem is TabViewItem t) CloseTab(t); });
        Add(VirtualKey.F4, Ctrl, () => { if (Tabs.SelectedItem is TabViewItem t) CloseTab(t); });
        Add(VirtualKey.Tab, Ctrl, () => SelectRelative(1));
        Add(VirtualKey.Tab, Ctrl | VirtualKeyModifiers.Shift, () => SelectRelative(-1));
        Add(VirtualKey.L, Ctrl, () => ActiveShell?.FocusSearch());
        Add(VirtualKey.F6, VirtualKeyModifiers.None, () => ActiveShell?.FocusSearch());
        Add(VirtualKey.F5, VirtualKeyModifiers.None, () => ActiveShell?.Reload());
        Add(VirtualKey.R, Ctrl, () => ActiveShell?.Reload());
        Add(VirtualKey.Left, VirtualKeyModifiers.Menu, () => ActiveShell?.GoBack());
        Add(VirtualKey.Right, VirtualKeyModifiers.Menu, () => ActiveShell?.GoForward());
        Add((VirtualKey)188, Ctrl, OpenSettings); // Ctrl+, like most Windows apps
        for (var i = 1; i <= 9; i++)
        {
            var n = i;
            Add(VirtualKey.Number0 + i, Ctrl, () =>
            {
                if (Tabs.TabItems.Count == 0) return;
                Tabs.SelectedIndex = n == 9 ? Tabs.TabItems.Count - 1 : Math.Min(n - 1, Tabs.TabItems.Count - 1);
            });
        }
    }

    void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && Mode != WindowMode.Normal) { SetMode(WindowMode.Normal); e.Handled = true; return; }

        var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
        if (RouteKey(e.Key, IsDown(VirtualKey.Control), IsDown(VirtualKey.Menu), IsDown(VirtualKey.Shift), focused)) e.Handled = true;
    }

    /// <summary>Gives a key to the page in front, unless you're typing or it belongs to a control or a window shortcut.</summary>
    internal bool RouteKey(VirtualKey key, bool ctrl, bool alt, bool shift, object? focused)
    {
        if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox) return false;
        if (alt || ActiveShell?.CurrentPage is not IKeyHandler page) return false;
        if (ctrl) return !shift && page.HandleCtrlKey(key);
        var isArrow = key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down;
        if (isArrow && focused is Slider or ListViewItem or GridViewItem) return false;
        return page.HandleKey(key, shift);
    }

    void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(RootGrid).Properties;
        if (props.IsXButton1Pressed) { ActiveShell?.GoBack(); e.Handled = true; }
        else if (props.IsXButton2Pressed) { ActiveShell?.GoForward(); e.Handled = true; }
    }

    public static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // ---------- session ----------

    void RestoreTabs()
    {
        var tabs = Settings.Current.RestoreTabs
            ? Settings.Current.OpenTabs.Where(r => !string.IsNullOrWhiteSpace(r)).ToList()
            : new List<string>();
        if (tabs.Count == 0) tabs.Add(Routes.Home);
        foreach (var r in tabs) OpenTab(r, select: false);
        var selected = Math.Clamp(Settings.Current.SelectedTab, 0, Tabs.TabItems.Count - 1);
        Tabs.SelectedIndex = selected;
        // the TabView resets its selection to the first tab when it first loads; re-apply after that
        // (to the tab that was opened since, if any: a notification's video, for example)
        _selectOnLoad = Tabs.TabItems[selected] as TabViewItem;
        Tabs.Loaded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_selectOnLoad != null && Tabs.TabItems.Contains(_selectOnLoad)) Tabs.SelectedItem = _selectOnLoad;
            _selectOnLoad = null;
        });
    }

    void RestoreWindowPlacement()
    {
        var s = Settings.Current;
        if (s.WindowWidth >= 600 && s.WindowHeight >= 400)
            AppWindow.Resize(new SizeInt32(s.WindowWidth, s.WindowHeight));
        else
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Resize(new SizeInt32((int)(area.Width * 0.8), (int)(area.Height * 0.85)));
            AppWindow.Move(new PointInt32(area.X + area.Width / 10, area.Y + (int)(area.Height * 0.075)));
        }
        if (s.WindowMaximized && AppWindow.Presenter is OverlappedPresenter p) p.Maximize();
    }

    void SaveSession()
    {
        var s = Settings.Current;
        s.OpenTabs = Tabs.TabItems.OfType<TabViewItem>().Select(t => (t.Tag as TabShell)?.CurrentRoute ?? Routes.Home).ToList();
        s.SelectedTab = Math.Max(0, Tabs.SelectedIndex);
        LocalLibrary.SaveHistory();
        if (Mode == WindowMode.Normal && AppWindow.Presenter is OverlappedPresenter p)
        {
            s.WindowMaximized = p.State == OverlappedPresenterState.Maximized;
            if (p.State == OverlappedPresenterState.Restored)
            {
                s.WindowWidth = AppWindow.Size.Width;
                s.WindowHeight = AppWindow.Size.Height;
            }
        }
        Settings.Save();
    }
}
