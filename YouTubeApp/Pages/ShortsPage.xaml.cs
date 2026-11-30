using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

/// <summary>Vertical Shorts player: scroll, arrow keys or the buttons move between Shorts, endlessly.</summary>
public sealed partial class ShortsPage : TabPage, IKeyHandler
{
    readonly List<string> _ids = new();
    int _index = -1;
    string? _sequence;
    bool _extending, _moveWhenReady;
    DateTime _lastSwipe;
    string _channelId = "", _title = "", _channelTitle = "";
    string _rating = "none";
    CancellationTokenSource _itemCts = new();

    public ShortsPage()
    {
        InitializeComponent();
        Player.ShortsMode = true;
        Player.UseAmbient(Glow, () => App.MainWindow.Mode == WindowMode.Normal && App.MainWindow.IsOnScreen && Shell == App.MainWindow.ActiveShell);
        Player.FullscreenToggleRequested += (_, _) =>
            App.MainWindow.SetMode(App.MainWindow.Mode == WindowMode.Fullscreen ? WindowMode.Normal : WindowMode.Fullscreen);
        App.MainWindow.ModeChanged += OnModeChanged;
        Root.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Root_PointerWheelChanged), true);
        Loaded += (_, _) => Focus(FocusState.Programmatic);
        PlayerHost.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!IsOnControl(e.OriginalSource)) Focus(FocusState.Programmatic);
        }), true);
    }

    public override string Route => _index >= 0 && _index < _ids.Count ? Routes.Shorts(_ids[_index]) : base.Route;

    protected override async Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Shorts", Glyph(""));
        _ids.Clear();
        _index = -1;
        _sequence = null;
        SetLoading(true);

        var start = Arg;
        if (string.IsNullOrEmpty(start))
        {
            // the Shorts tab: start from popular Shorts, then follow YouTube's own sequence
            var seeds = await InnerTube.ShortsSeedAsync("#shorts", ct);
            if (seeds.Count == 0) { SetLoading(false); ShowError("Couldn't load Shorts right now."); return; }
            start = seeds[Random.Shared.Next(Math.Min(seeds.Count, 6))];
        }
        _ids.Add(start);
        await ShowAsync(0);
        await ExtendAsync(ct);
        SetLoading(false);
    }

    async Task ExtendAsync(CancellationToken ct)
    {
        if (_extending || _ids.Count == 0) return;
        _extending = true;
        try
        {
            var (ids, next) = await InnerTube.ShortsSequenceAsync(_sequence == null ? _ids[^1] : null, _sequence, ct);
            var added = 0;
            foreach (var id in ids) if (!_ids.Contains(id)) { _ids.Add(id); added++; }
            // continuation pages sometimes run dry; re-seed from the last Short to keep going
            _sequence = added >= 3 ? next : null;
            if (added == 0 && next != null)
            {
                (ids, _) = await InnerTube.ShortsSequenceAsync(_ids[^1], null, ct);
                foreach (var id in ids) if (!_ids.Contains(id)) _ids.Add(id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("Shorts sequence: " + ex.Message); }
        finally
        {
            _extending = false;
            UpdateNavButtons();
            // swiped before the next Shorts had arrived: go there now
            if (_moveWhenReady && _index + 1 < _ids.Count) { _moveWhenReady = false; _ = ShowAsync(_index + 1); }
        }
    }

    async Task ShowAsync(int index)
    {
        if (index < 0 || index >= _ids.Count) return;
        _index = index;
        _itemCts.Cancel();
        _itemCts = new CancellationTokenSource();
        var ct = _itemCts.Token;
        var id = _ids[index];
        UpdateNavButtons();
        TitleText.Text = MetaText.Text = ChannelName.Text = LikeText.Text = "";
        ChannelAvatar.ProfilePicture = null;
        _rating = "none";
        LikeButton.IsChecked = false;
        _ = Player.LoadAsync(id, false, TimeSpan.Zero, autoPlay: CanAutoplay);
        Player.SetInfo("", "", new Uri($"https://i.ytimg.com/vi/{id}/hqdefault.jpg"));
        if (_index >= _ids.Count - 3) _ = ExtendAsync(Cts.Token);
        if (CanAutoplay && _index + 1 < _ids.Count) Yt.Prefetch(_ids[_index + 1]);   // so the next swipe starts right away

        try
        {
            var v = await Yt.Client.Videos.GetAsync(id, ct);
            _title = v.Title;
            _channelId = v.Author.ChannelId.Value;
            _channelTitle = v.Author.ChannelTitle;
            TitleText.Text = v.Title;
            ChannelName.Text = v.Author.ChannelTitle;
            ChannelAvatar.DisplayName = v.Author.ChannelTitle;
            MetaText.Text = Fmt.Join(Fmt.Views(v.Engagement.ViewCount), Fmt.Ago(v.UploadDate));
            LikeText.Text = v.Engagement.LikeCount > 0 ? Fmt.Count(v.Engagement.LikeCount) : "Like";
            SetTitle($"{v.Title} - Shorts", Glyph(""));
            Player.SetInfo(v.Title, v.Author.ChannelTitle, new Uri($"https://i.ytimg.com/vi/{id}/hqdefault.jpg"));
            LocalLibrary.Record(id, v.Title, _channelId, _channelTitle, 0, v.Duration?.TotalSeconds ?? 0);

            var ch = await Yt.Client.Channels.GetAsync(_channelId, ct);
            if (Yt.BestThumb(ch.Thumbnails, 72) is { } avatar) ChannelAvatar.ProfilePicture = new BitmapImage(avatar) { DecodePixelWidth = 36 };
            if (DataApi.Available)
            {
                _rating = await DataApi.GetRatingAsync(id, ct);
                LikeButton.IsChecked = _rating == "like";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Settings.Log("Short info: " + ex.Message); }
    }

    void UpdateNavButtons()
    {
        UpButton.IsEnabled = _index > 0;
        DownButton.IsEnabled = _index < _ids.Count - 1;
    }

    void Move(int delta)
    {
        var target = _index + delta;
        if (target >= _ids.Count && _ids.Count > 0)
        {
            _moveWhenReady = true;
            _ = ExtendAsync(Cts.Token);
            return;
        }
        _moveWhenReady = false;
        if (target < 0 || target >= _ids.Count) return;
        _ = ShowAsync(target);
    }

    void Root_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (DateTime.UtcNow - _lastSwipe < TimeSpan.FromMilliseconds(450)) return;
        var delta = e.GetCurrentPoint(Root).Properties.MouseWheelDelta;
        if (delta == 0) return;
        _lastSwipe = DateTime.UtcNow;
        Move(delta < 0 ? 1 : -1);
        e.Handled = true;
    }

    void Up_Click(object sender, RoutedEventArgs e) => Move(-1);
    void Down_Click(object sender, RoutedEventArgs e) => Move(1);

    public override void OnTabActivated() => Player.StartIfPending();
    public override void PauseMedia() => Player.Suspend();

    public bool HandleCtrlKey(VirtualKey key) => false;

    public bool HandleKey(VirtualKey key, bool shift)
    {
        switch (key)
        {
            case VirtualKey.Down: case VirtualKey.PageDown: Move(1); return true;
            case VirtualKey.Up: case VirtualKey.PageUp: Move(-1); return true;
            case VirtualKey.Space: case VirtualKey.K: Player.TogglePlay(); return true;
            case VirtualKey.Left: Player.SeekBy(-5); return true;
            case VirtualKey.Right: Player.SeekBy(5); return true;
            case VirtualKey.M: Player.ToggleMute(); return true;
            case VirtualKey.C: Player.ToggleCaptions(); return true;
            case (VirtualKey)187: case VirtualKey.Add: Player.ChangeCaptionSize(1); return true;        // + : bigger captions
            case (VirtualKey)189: case VirtualKey.Subtract: Player.ChangeCaptionSize(-1); return true;  // - : smaller captions
            case VirtualKey.F: App.MainWindow.SetMode(App.MainWindow.Mode == WindowMode.Fullscreen ? WindowMode.Normal : WindowMode.Fullscreen); return true;
            default: return false;
        }
    }

    async void Like_Click(object sender, RoutedEventArgs e)
    {
        LikeButton.IsChecked = _rating == "like";
        if (_index < 0 || !await AuthUi.RequireSignInAsync(XamlRoot, "like videos")) return;
        try
        {
            var rating = _rating == "like" ? "none" : "like";
            await DataApi.RateAsync(_ids[_index], rating);
            _rating = rating;
            LikeButton.IsChecked = rating == "like";
        }
        catch (Exception ex) { ReportError(ex); }
    }

    void Comments_Click(object sender, RoutedEventArgs e) => OpenFull_Click(sender, e);

    void OpenFull_Click(object sender, RoutedEventArgs e)
    {
        if (_index >= 0) Shell.Navigate(Routes.Watch(_ids[_index], Player.Position.TotalSeconds));
    }

    async void Share_Click(object sender, RoutedEventArgs e)
    {
        if (_index < 0) return;
        CopyText($"https://youtube.com/shorts/{_ids[_index]}");
        ShareText.Text = "Copied!";
        await Task.Delay(1500);
        ShareText.Text = "Share";
    }

    void Channel_Click(object sender, RoutedEventArgs e)
    {
        if (_channelId.Length > 0) Shell.Navigate(Routes.Channel(_channelId));
    }

    void OnModeChanged(object? sender, EventArgs e) => SizePlayer();
    void Root_SizeChanged(object sender, SizeChangedEventArgs e) => SizePlayer();

    void SizePlayer()
    {
        var full = App.MainWindow.Mode == WindowMode.Fullscreen && Shell == App.MainWindow.ActiveShell;
        var h = Math.Max(300, Root.ActualHeight - (full ? 0 : 32));
        PlayerHost.Height = h;
        PlayerHost.Width = h * 9 / 16;
        Player.IsFullscreen = full;
        Player.SetCorners(full ? 0 : 16);
        Glow.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        Glow.SetPlayerSize(PlayerHost.Width, PlayerHost.Height);
    }

    protected override void Cleanup()
    {
        _itemCts.Cancel();
        if (App.MainWindow.Mode != WindowMode.Normal) App.MainWindow.SetMode(WindowMode.Normal);
        App.MainWindow.ModeChanged -= OnModeChanged;
        Player.Dispose();
    }
}
