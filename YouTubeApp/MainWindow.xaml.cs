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

        RestoreWindowPlacement();
        RestoreTabs();

        AppWindow.Closing += (_, _) => { SaveSession(); NotificationService.Stop(); };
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
    }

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
                if (active.CurrentPage is WatchPage watch) { watch.OnTabActivated(); watch.FocusPlayer(fromClick: false); }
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
        Tabs.Visibility = normal ? Visibility.Visible : Visibility.Collapsed;
        MiniBar.Visibility = mode == WindowMode.Mini ? Visibility.Visible : Visibility.Collapsed;
        MiniTitle.Text = miniTitle ?? "";
        SetTitleBar(mode == WindowMode.Mini ? MiniBar : DragRegion);
        foreach (var sh in ContentHost.Children.OfType<TabShell>()) sh.SetChromeVisible(normal);
        ModeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void BringToFront()
    {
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

        var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);        if (focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox) return;
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu)) return;
        var isArrow = e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down;
        if (isArrow && focused is Slider or ListViewItem or GridViewItem) return;

        if (ActiveShell?.CurrentPage is IKeyHandler handler && handler.HandleKey(e.Key, IsDown(VirtualKey.Shift)))
            e.Handled = true;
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
        var tabs = Settings.Current.OpenTabs.Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
        if (tabs.Count == 0) tabs.Add(Routes.Home);
        foreach (var r in tabs) OpenTab(r, select: false);
        var selected = Math.Clamp(Settings.Current.SelectedTab, 0, Tabs.TabItems.Count - 1);
        Tabs.SelectedIndex = selected;
        // the TabView resets its selection to the first tab when it first loads; re-apply after that
        Tabs.Loaded += (_, _) => DispatcherQueue.TryEnqueue(() => { if (selected < Tabs.TabItems.Count) Tabs.SelectedIndex = selected; });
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
