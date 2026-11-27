using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class WatchPage : TabPage, IKeyHandler
{
    static readonly Dictionary<string, TimeSpan> ResumePositions = new();

    string _videoId = "";
    string _channelId = "";
    string? _subscriptionId;
    string _rating = "none";
    string? _commentsToken;
    long? _likeCount;
    bool _expanded, _fullscreen;
    readonly ObservableCollection<object> _comments = new();
    readonly ObservableCollection<object> _side = new();

    public WatchPage()
    {
        InitializeComponent();
        CommentsList.ItemsSource = _comments;
        SideList.ItemsSource = _side;
        SetupCards(SideList);
        Player.FullscreenToggleRequested += (_, _) => App.MainWindow.SetFullscreen(!App.MainWindow.IsFullscreen);
        App.MainWindow.FullscreenChanged += OnWindowFullscreenChanged;
        AuthService.Instance.StateChanged += OnAuthChanged;
    }

    public override string Route => _videoId.Length == 0 ? base.Route : Routes.Watch(_videoId, Player.Position.TotalSeconds);

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var arg = Arg;
        var at = arg.IndexOf('@');
        _videoId = at < 0 ? arg : arg[..at];
        var start = at < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(double.TryParse(arg[(at + 1)..], out var s) ? s : 0);
        if (start == TimeSpan.Zero && LastNavigationMode != NavigationMode.New && ResumePositions.TryGetValue(_videoId, out var resume))
            start = resume;

        SetTitle("Loading…", Glyph(""));
        var video = await Yt.Client.Videos.GetAsync(_videoId, ct);
        ct.ThrowIfCancellationRequested();

        _channelId = video.Author.ChannelId.Value;
        SetTitle(video.Title, Glyph(""));
        TitleText.Text = video.Title;
        ChannelName.Content = video.Author.ChannelTitle;
        ChannelAvatar.DisplayName = video.Author.ChannelTitle;
        _likeCount = video.Engagement.LikeCount;
        LikeCountText.Text = _likeCount > 0 ? Fmt.Count(_likeCount.Value) : "";
        MetaText.Text = Fmt.Join($"{video.Engagement.ViewCount:N0} views", video.UploadDate.ToString("MMM d, yyyy"));
        SetDescription(video.Description);
        SideHeader.Text = $"More from {video.Author.ChannelTitle}";

        _ = Player.LoadAsync(_videoId, video.Duration is null, start);
        _ = Guard(() => LoadChannelAsync(ct));
        _ = Guard(() => LoadAccountStateAsync(ct));
        _ = Guard(() => LoadSideAsync(ct));
        _ = Guard(() => LoadCommentsAsync(reset: true, ct));
    }

    async Task LoadChannelAsync(CancellationToken ct)
    {
        var ch = await Yt.Client.Channels.GetAsync(_channelId, ct);
        var avatar = Yt.BestThumb(ch.Thumbnails, 88);
        if (avatar != null)
        {
            ChannelAvatar.ProfilePicture = new BitmapImage(avatar) { DecodePixelWidth = 40 };
            SetTitle(TitleText.Text, ImageIcon(avatar));
        }
    }

    async Task LoadAccountStateAsync(CancellationToken ct)
    {
        SubscribeButton.Content = "Subscribe";
        SubscribeButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        LikeButton.IsChecked = DislikeButton.IsChecked = false;
        SubscriberText.Text = "";
        if (!DataApi.Available) return;

        var subId = DataApi.SubscriptionIdAsync(_channelId, ct);
        var rating = DataApi.GetRatingAsync(_videoId, ct);
        var subs = DataApi.SubscriberCountAsync(_channelId, ct);
        _subscriptionId = await subId;
        _rating = await rating;
        var count = await subs;
        SubscriberText.Text = count is { } c ? $"{Fmt.Count(c)} subscribers" : "";
        UpdateSubscribeButton();
        UpdateRatingButtons();
    }

    async Task LoadSideAsync(CancellationToken ct)
    {
        _side.Clear();
        var items = new List<object>();
        await foreach (var v in Yt.Client.Channels.GetUploadsAsync(_channelId, ct))
        {
            if (v.Id.Value == _videoId) continue;
            items.Add(Yt.FromPlaylistVideo(v));
            if (items.Count >= 20) break;
        }
        await DataApi.EnrichAsync(items, ct);
        foreach (var i in items) _side.Add(i);
    }

    async Task LoadCommentsAsync(bool reset, CancellationToken ct)
    {
        if (reset) { _comments.Clear(); _commentsToken = null; }
        var signedIn = DataApi.Available;
        CommentsSignIn.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        CommentsStatus.Visibility = Visibility.Collapsed;
        MoreComments.Visibility = Visibility.Collapsed;
        if (!signedIn) return;

        var (items, next, disabled) = await DataApi.CommentsAsync(_videoId, _commentsToken, ct);
        if (disabled)
        {
            CommentsStatus.Text = "Comments are turned off.";
            CommentsStatus.Visibility = Visibility.Visible;
            return;
        }
        foreach (var c in items) _comments.Add(c);
        _commentsToken = next;
        MoreComments.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
        if (_comments.Count == 0) { CommentsStatus.Text = "No comments yet."; CommentsStatus.Visibility = Visibility.Visible; }
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_videoId.Length == 0) return;
        _ = Guard(() => LoadAccountStateAsync(Cts.Token));
        if (_comments.Count == 0) _ = Guard(() => LoadCommentsAsync(reset: true, Cts.Token));
    });

    protected override void Cleanup()
    {
        if (_videoId.Length > 0)
        {
            var pos = Player.Position;
            if (pos > TimeSpan.FromSeconds(10)) ResumePositions[_videoId] = pos;
        }
        if (_fullscreen) App.MainWindow.SetFullscreen(false);
        App.MainWindow.FullscreenChanged -= OnWindowFullscreenChanged;
        AuthService.Instance.StateChanged -= OnAuthChanged;
        Player.Dispose();
    }

    // ---------- description with clickable links and timestamps ----------

    [GeneratedRegex(@"(https?://[^\s]+)|(?<![\w:])((?:\d{1,2}:)?\d{1,2}:\d{2})(?![\w:])")]
    private static partial Regex LinkOrTime();

    void SetDescription(string text)
    {
        Description.Blocks.Clear();
        var p = new Paragraph();
        var last = 0;
        foreach (Match m in LinkOrTime().Matches(text))
        {
            if (m.Index > last) p.Inlines.Add(new Run { Text = text[last..m.Index] });
            var link = new Hyperlink();
            link.Inlines.Add(new Run { Text = m.Value });
            if (m.Groups[1].Success)
            {
                var url = m.Value;
                link.Click += async (_, _) =>
                {
                    if (Routes.FromUrl(url) is { } route) App.MainWindow.OpenTab(route, select: true, nextToCurrent: true);
                    else if (Uri.TryCreate(url, UriKind.Absolute, out var u)) await Launcher.LaunchUriAsync(u);
                };
            }
            else
            {
                var parts = m.Value.Split(':').Select(int.Parse).Reverse().ToArray();
                var secs = parts[0] + parts[1] * 60 + (parts.Length > 2 ? parts[2] * 3600 : 0);
                link.Click += (_, _) => { Player.SeekTo(TimeSpan.FromSeconds(secs)); Player.Play(); Scroller.ChangeView(null, 0, null); };
            }
            p.Inlines.Add(link);
            last = m.Index + m.Length;
        }
        if (last < text.Length) p.Inlines.Add(new Run { Text = text[last..] });
        Description.Blocks.Add(p);
        _expanded = false;
        Description.MaxLines = 4;
        MoreButton.Content = "Show more";
        MoreButton.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        _expanded = !_expanded;
        Description.MaxLines = _expanded ? 0 : 4;
        MoreButton.Content = _expanded ? "Show less" : "Show more";
    }

    // ---------- actions ----------

    void Channel_Click(object sender, RoutedEventArgs e)
    {
        if (_channelId.Length == 0) return;
        if (MainWindow.IsDown(VirtualKey.Control)) App.MainWindow.OpenTab(Routes.Channel(_channelId), false, true);
        else Shell.Navigate(Routes.Channel(_channelId));
    }

    async void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        if (!await AuthUi.RequireSignInAsync(XamlRoot, "subscribe to channels")) return;
        SubscribeButton.IsEnabled = false;
        try
        {
            if (_subscriptionId == null) _subscriptionId = await DataApi.SubscribeAsync(_channelId);
            else { await DataApi.UnsubscribeAsync(_subscriptionId); _subscriptionId = null; }
            UpdateSubscribeButton();
        }
        catch (Exception ex) { ReportError(ex); }
        finally { SubscribeButton.IsEnabled = true; }
    }

    void UpdateSubscribeButton()
    {
        var subscribed = _subscriptionId != null;
        SubscribeButton.Content = subscribed ? "Subscribed" : "Subscribe";
        SubscribeButton.Style = (Style)Application.Current.Resources[subscribed ? "DefaultButtonStyle" : "AccentButtonStyle"];
        SubscribeButton.CornerRadius = new CornerRadius(18);
        SubscribeButton.Padding = new Thickness(16, 7, 16, 7);
    }

    async void Like_Click(object sender, RoutedEventArgs e) => await RateAsync(_rating == "like" ? "none" : "like");
    async void Dislike_Click(object sender, RoutedEventArgs e) => await RateAsync(_rating == "dislike" ? "none" : "dislike");

    async Task RateAsync(string rating)
    {
        UpdateRatingButtons(); // undo the toggle until the API confirms
        if (!await AuthUi.RequireSignInAsync(XamlRoot, "like videos")) return;
        try
        {
            var wasLiked = _rating == "like";
            await DataApi.RateAsync(_videoId, rating);
            _rating = rating;
            if (_likeCount is { } n)
            {
                _likeCount = n + (rating == "like" ? 1 : 0) - (wasLiked ? 1 : 0);
                LikeCountText.Text = Fmt.Count(_likeCount.Value);
            }
        }
        catch (Exception ex) { ReportError(ex); }
        UpdateRatingButtons();
    }

    void UpdateRatingButtons()
    {
        LikeButton.IsChecked = _rating == "like";
        DislikeButton.IsChecked = _rating == "dislike";
    }

    async void Share_Click(object sender, RoutedEventArgs e)
    {
        var secs = (int)Player.Position.TotalSeconds;
        CopyText(MainWindow.IsDown(VirtualKey.Shift) && secs > 0 ? $"https://youtu.be/{_videoId}?t={secs}" : $"https://youtu.be/{_videoId}");
        ShareText.Text = "Copied!";
        await Task.Delay(1500);
        ShareText.Text = "Copy link";
    }

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.SignInAsync(XamlRoot);

    void MoreComments_Click(object sender, RoutedEventArgs e) => _ = Guard(() => LoadCommentsAsync(reset: false, Cts.Token));

    // ---------- layout ----------

    void Root_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutMode();

    void PlayerHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fullscreen || Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5) return;
        SizePlayer();
    }

    void SizePlayer()
    {
        if (_fullscreen)
        {
            PlayerHost.Height = Root.ActualHeight;
            return;
        }
        var w = PlayerHost.ActualWidth;
        if (w <= 0) return;
        PlayerHost.Height = Math.Min(w * 9 / 16, Math.Max(240, Root.ActualHeight * 0.8));
    }

    void UpdateLayoutMode()
    {
        var wide = Root.ActualWidth >= 1100 && !_fullscreen;
        SideColumn.Width = wide ? new GridLength(400) : new GridLength(0);
        Grid.SetColumn(SidePanel, wide ? 1 : 0);
        Grid.SetRow(SidePanel, wide ? 0 : 1);
        SidePanel.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        SizePlayer();
    }

    void OnWindowFullscreenChanged(object? sender, EventArgs e)
    {
        _fullscreen = App.MainWindow.IsFullscreen && Shell == App.MainWindow.ActiveShell;
        Player.IsFullscreen = _fullscreen;
        Layout.Padding = _fullscreen ? new Thickness(0) : new Thickness(24, 16, 24, 32);
        Layout.MaxWidth = _fullscreen ? double.PositiveInfinity : 1760;
        PlayerHost.CornerRadius = new CornerRadius(_fullscreen ? 0 : 12);
        foreach (var child in MainColumn.Children)
            if (child != PlayerHost) child.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        Scroller.VerticalScrollMode = _fullscreen ? ScrollMode.Disabled : ScrollMode.Enabled;
        Scroller.VerticalScrollBarVisibility = _fullscreen ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        if (_fullscreen) Scroller.ChangeView(null, 0, null, true);
        UpdateLayoutMode();
        DispatcherQueue.TryEnqueue(SizePlayer);
    }

    // ---------- keyboard ----------

    public bool HandleKey(VirtualKey key, bool shift)
    {
        switch (key)
        {
            case VirtualKey.Space:
            case VirtualKey.K: Player.TogglePlay(); return true;
            case VirtualKey.J: Player.SeekBy(-10); return true;
            case VirtualKey.L: Player.SeekBy(10); return true;
            case VirtualKey.Left: Player.SeekBy(-5); return true;
            case VirtualKey.Right: Player.SeekBy(5); return true;
            case VirtualKey.F: App.MainWindow.SetFullscreen(!App.MainWindow.IsFullscreen); return true;
            case VirtualKey.M: Player.ToggleMute(); return true;
            case VirtualKey.Up when _fullscreen: Player.ChangeVolume(5); return true;
            case VirtualKey.Down when _fullscreen: Player.ChangeVolume(-5); return true;
            case VirtualKey.Home: Player.SeekTo(TimeSpan.Zero); return true;
            default: return false;
        }
    }
}
