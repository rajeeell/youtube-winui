using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public interface IKeyHandler
{
    bool HandleKey(VirtualKey key, bool shift);
    /// <summary>A key pressed with Ctrl (and neither Shift nor Alt) that isn't one of the window's own shortcuts.</summary>
    bool HandleCtrlKey(VirtualKey key);
}

/// <summary>
/// Base for every page shown inside a tab. Expects (optionally) these named elements in the page XAML:
/// "LoadingRing" (ProgressRing), "ErrorBar" (InfoBar), "EmptyText" (TextBlock).
/// </summary>
public class TabPage : Page
{
    string _route = Routes.Home;
    bool _loaded;
    protected CancellationTokenSource Cts { get; private set; } = new();
    protected NavigationMode LastNavigationMode { get; private set; }

#if TESTHOOKS
    public TabPage() => TestHooks.Track(this);
#endif
    public TabShell Shell => (TabShell)Frame.Tag;
    public virtual string Route => _route;
    protected string Arg => Routes.Parse(_route).Arg;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        LastNavigationMode = e.NavigationMode;
        var route = e.Parameter as string ?? Routes.Home;
        if (_loaded && route == _route) { OnResumed(); return; }   // cached page, same content
        _route = route;
        Reload();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        if (NavigationCacheMode == NavigationCacheMode.Disabled) Close();
    }

    protected virtual void OnResumed() => SetTitle(TitleText, TitleIcon);

    string TitleText { get; set; } = "";
    IconSource? TitleIcon { get; set; }

    public void Reload()
    {
        Cts.Cancel();
        Cts = new CancellationTokenSource();
        _loaded = true;
        ShowError(null);
        _ = Guard(() => LoadAsync(Cts.Token));
    }

    /// <summary>Refresh button / F5.</summary>
    public virtual void UserReload() => Reload();

    /// <summary>Tab was closed (or the page navigated away and isn't cached).</summary>
    public void Close()
    {
        Cts.Cancel();
        _loaded = false;
        Cleanup();
    }

    protected virtual Task LoadAsync(CancellationToken ct) => Task.CompletedTask;
    protected virtual void Cleanup() { }

    /// <summary>The tab was switched to, or the window came back from the tray.</summary>
    public virtual void OnTabActivated() { }

    /// <summary>The window is hiding to the tray: stop any playback.</summary>
    public virtual void PauseMedia() { }

    /// <summary>Whether a video on this page may start playing now (its tab is in front and the window is shown).</summary>
    protected bool CanAutoplay => Shell == App.MainWindow.ActiveShell && !App.MainWindow.IsHiddenToTray;

    protected void SetTitle(string title, IconSource? icon = null)
    {
        TitleText = title;
        TitleIcon = icon;
        if (Frame?.Tag is TabShell) Shell.SetTitle(title, icon);
    }

    protected static IconSource Glyph(string glyph) => new FontIconSource { Glyph = glyph };

    protected static IconSource ImageIcon(Uri? uri) => uri == null
        ? new FontIconSource { Glyph = "" }
        : new ImageIconSource { ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(uri) { DecodePixelWidth = 32 } };

    // ---------- loading / errors ----------

    protected void SetLoading(bool on)
    {
        if (FindName("LoadingRing") is ProgressRing r) { r.IsActive = on; r.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
    }

    protected void ShowError(string? message)
    {
        if (FindName("ErrorBar") is InfoBar bar)
        {
            bar.Message = message ?? "";
            bar.IsOpen = message != null;
        }
    }

    protected void ShowEmpty(string? message)
    {
        if (FindName("EmptyText") is TextBlock t)
        {
            t.Text = message ?? "";
            t.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    protected async Task Guard(Func<Task> work)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportError(ex); }
    }

    protected void ReportError(Exception ex)
    {
        SetLoading(false);
        if (ex is TokenResponseException token && AuthService.IsRevoked(token))
        {
            AuthService.Instance.HandleExpired();
            ShowError("Your Google sign-in expired. Please sign in again.");
            return;
        }
        Settings.Log($"{GetType().Name}: {ex}");
        var msg = ex is Google.GoogleApiException g ? g.Error?.Message ?? g.Message : ex.Message;
        ShowError(msg);
    }

    /// <summary>Hooks a collection's loading/empty/error state to the page's standard indicators.</summary>
    protected void Bind(ListViewBase list, IncrementalCollection items, string emptyMessage = "Nothing to show here yet.")
    {
        ShowEmpty(null);
        SetLoading(true);
        items.LoadingChanged += (_, _) =>
        {
            SetLoading(items.IsLoading && items.Count == 0);
            if (!items.IsLoading) ShowEmpty(items.Count == 0 && !items.HasMoreItems ? emptyMessage : null);
        };
        items.Failed += (_, ex) => ReportError(ex);
        list.ItemsSource = items;
    }

    // ---------- card interactions ----------

    /// <summary>Click = open here; Ctrl+click or middle-click = open in a background tab; right-click = menu.</summary>
    protected void SetupCards(ListViewBase list, bool adaptiveGrid = false, double minItemWidth = 300)
    {
        list.IsItemClickEnabled = true;
        list.SelectionMode = ListViewSelectionMode.None;
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is not CardItem c) return;
            if (MainWindow.IsDown(VirtualKey.Control)) App.MainWindow.OpenTab(c.Route, select: false, nextToCurrent: true);
            else Shell.Navigate(c.Route);
        };
        list.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!e.GetCurrentPoint(list).Properties.IsMiddleButtonPressed) return;
            if ((e.OriginalSource as FrameworkElement)?.DataContext is CardItem c)
            {
                App.MainWindow.OpenTab(c.Route, select: false, nextToCurrent: true);
                e.Handled = true;
            }
        }), true);
        list.AddHandler(RightTappedEvent, new RightTappedEventHandler((_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not CardItem c) return;
            CardMenu(c).ShowAt(list, e.GetPosition(list));
            e.Handled = true;
        }), true);

        if (adaptiveGrid)
        {
            void Resize()
            {
                if (list.ItemsPanelRoot is not ItemsWrapGrid panel) return;
                var avail = list.ActualWidth - list.Padding.Left - list.Padding.Right - 2;
                if (avail <= 0) return;
                var cols = Math.Max(1, (int)(avail / minItemWidth));
                panel.ItemWidth = Math.Floor(avail / cols);
            }
            list.SizeChanged += (_, _) => Resize();
            list.Loaded += (_, _) => Resize();
            list.LayoutUpdated += (_, _) => { if (list.ItemsPanelRoot is ItemsWrapGrid { ItemWidth: double.NaN }) Resize(); };
        }
    }

    protected MenuFlyout CardMenu(CardItem c)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action a)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            i.Click += (_, _) => a();
            menu.Items.Add(i);
        }
        Add("Open", "", () => Shell.Navigate(c.Route));
        Add("Open in new tab", "", () => App.MainWindow.OpenTab(c.Route, select: true, nextToCurrent: true));
        Add("Open in background tab", "", () => App.MainWindow.OpenTab(c.Route, select: false, nextToCurrent: true));
        if (c is VideoItem video)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            if (LocalLibrary.IsInWatchLater(video.Id)) Add("Remove from Watch later", "", () => LocalLibrary.RemoveFromWatchLater(video.Id));
            else Add("Save to Watch later", "", () => LocalLibrary.AddToWatchLater(video));
            if (LocalLibrary.GetProgress(video.Id) > 0 || this is LibraryPage)
                Add("Remove from watch history", "", () => LocalLibrary.RemoveFromHistory(video.Id));
            if (video.ChannelId.Length > 0)
                Add($"Go to {video.ChannelTitle}", "", () => Shell.Navigate(Routes.Channel(video.ChannelId)));

            // teach the For you feed, like YouTube's "Not interested" / "Don't recommend channel"
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Not interested", "", () =>
            {
                LocalLibrary.MarkNotInterested(video.Id);
                (this as HomePage)?.RemoveFromFeed(v => v.Id == video.Id);
            });
            if (video.ChannelId.Length > 0)
                Add("Don't recommend channel", "", () =>
                {
                    LocalLibrary.BlockChannel(video.ChannelId);
                    (this as HomePage)?.RemoveFromFeed(v => v.ChannelId == video.ChannelId);
                });
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Copy link", "", () => CopyText(c.WebUrl));
        return menu;
    }

    /// <summary>True when a pointer event started on an interactive control (button, slider, toggle…).</summary>
    protected static bool IsOnControl(object? source)
    {
        for (var d = source as DependencyObject; d != null; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d))
        {
            if (d is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or Microsoft.UI.Xaml.Controls.Primitives.RangeBase
                or ToggleSwitch or TextBox or ComboBox) return true;
            if (d is Controls.VideoPlayer) return false;
        }
        return false;
    }

    protected static void CopyText(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
    }
}
