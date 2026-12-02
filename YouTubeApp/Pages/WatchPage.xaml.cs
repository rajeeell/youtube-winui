using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class WatchPage : TabPage, IKeyHandler
{
    string _videoId = "";
    string _title = "";
    string _channelId = "";
    string _channelTitle = "";
    string? _listId;
    string? _subscriptionId;
    string _rating = "none";
    string? _commentsToken;
    bool _commentsNewest;
    long? _likeCount;
    bool _expanded, _nextIsWatch;
    string? _relatedToken;
    string? _ytCommentsToken;
    bool _commentsOff;      // YouTube itself says comments are off for this video
    bool _commentsViaWeb;   // reading this video's comments from youtube.com instead of the Data API
    static bool _apiCommentsDenied;   // this sign-in isn't allowed to read comments through the Data API
    int _commentsLoad;
    readonly ObservableCollection<object> _comments = new();
    readonly ObservableCollection<object> _side = new();
    readonly List<VideoItem> _related = new();
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _historyTimer;

    // playlist queue
    List<VideoItem> _queue = new();
    int _queueIndex = -1;
    static bool _shuffle, _loopList;
    int? _shuffleNext;

    public static void SetShuffle(bool on) => _shuffle = on;

    public WatchPage()
    {
        InitializeComponent();
        CommentsList.ItemsSource = _comments;
        SideList.ItemsSource = _side;
        SetupCards(SideList);
        AutoplaySwitch.IsOn = Settings.Current.Autoplay;

        Player.FullscreenToggleRequested += (_, _) => ToggleMode(WindowMode.Fullscreen);
        Player.MiniToggleRequested += (_, _) => ToggleMode(WindowMode.Mini);
        Player.TheaterToggleRequested += (_, _) => ToggleTheater();
        Player.NextRequested += (_, _) => PlayNext(userRequested: true);
        Player.PreviousRequested += (_, _) => PlayPrevious();
        Player.MediaEnded += Player_MediaEnded;
        Player.AutoplayChanged += (_, _) => { AutoplaySwitch.IsOn = Settings.Current.Autoplay; UpdateNextState(); };

        Player.UseAmbient(Glow, () => App.MainWindow.Mode == WindowMode.Normal && App.MainWindow.IsOnScreen && Shell == App.MainWindow.ActiveShell);

        App.MainWindow.ModeChanged += OnWindowModeChanged;
        AuthService.Instance.StateChanged += OnAuthChanged;

        _historyTimer = DispatcherQueue.CreateTimer();
        _historyTimer.Interval = TimeSpan.FromSeconds(5);
        _historyTimer.Tick += HistoryTimer_Tick;

        Loaded += (_, _) => { ApplyLayout(); FocusPlayer(fromClick: false); };
        // clicking the video gives the player keyboard focus, so Space/K/F/J/L etc. go to it (like YouTube)
        PlayerHost.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            // only the video picture takes focus: moving focus off a button mid-press cancels its click
            if (!IsOnControl(e.OriginalSource)) FocusPlayer(fromClick: true);
        }), true);
    }

    /// <summary>This tab was just shown: start a video that was waiting in the background.</summary>
    public override void OnTabActivated() => Player.StartIfPending();
    public override void PauseMedia() => Player.Suspend();

    public void FocusPlayer(bool fromClick)
    {
        // don't steal focus from a box you're typing in, unless you clicked the video
        if (!fromClick && XamlRoot != null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox) return;
        Focus(FocusState.Programmatic);
    }

    public override string Route => _videoId.Length == 0 ? base.Route : Routes.Watch(_videoId, Player.Position.TotalSeconds, _listId);

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var (id, seconds, list) = Routes.ParseWatch(Arg);
        _videoId = id;
        _listId = list;
        _ytCommentsToken = null;
        _commentsOff = false;
        _commentsViaWeb = _apiCommentsDenied;
        var start = seconds > 0 ? TimeSpan.FromSeconds(seconds)
            : Settings.Current.ResumePlayback ? LocalLibrary.ResumePoint(id) ?? TimeSpan.Zero : TimeSpan.Zero;

        // get the streams while the title and details load, so the video starts as soon as they're here
        if (CanAutoplay || Shell.ContinuePlayback) Yt.Prefetch(id);
        SetTitle("Loading…", Glyph(""));
        var video = await Yt.Client.Videos.GetAsync(_videoId, ct);
        ct.ThrowIfCancellationRequested();

        _title = video.Title;
        _channelId = video.Author.ChannelId.Value;
        _channelTitle = video.Author.ChannelTitle;
        SetTitle(video.Title, Glyph(""));
        TitleText.Text = video.Title;
        ChannelName.Content = video.Author.ChannelTitle;
        ChannelAvatar.DisplayName = video.Author.ChannelTitle;
        _likeCount = video.Engagement.LikeCount;
        LikeCountText.Text = _likeCount > 0 ? Fmt.Count(_likeCount.Value) : "";
        MetaText.Text = Fmt.Join($"{video.Engagement.ViewCount:N0} views", video.UploadDate.ToString("MMM d, yyyy"));
        SetDescription(video.Description);

        var chapters = ParseChapters(video.Description);
        Player.SetChapters(chapters);
        ShowChapterChips(chapters);
        Player.SetInfo(video.Title, video.Author.ChannelTitle, new Uri($"https://i.ytimg.com/vi/{_videoId}/hqdefault.jpg"));

        // a tab opened or restored in the background waits until you switch to it, like a browser
        // (a tab that was already playing carries on to its next video, like a playlist in a background tab)
        var visible = CanAutoplay || (Shell.ContinuePlayback && !App.MainWindow.IsHiddenToTray);
        Shell.ContinuePlayback = false;
        _ = Player.LoadAsync(_videoId, video.Duration is null || video.Duration == TimeSpan.Zero, start, autoPlay: visible);
        // it counts as watched once it's actually playing (see RecordHistory), not when a tab is merely restored
        _historyTimer.Start();

        _ = Guard(() => LoadChannelAsync(ct));
        _ = Guard(() => LoadAccountStateAsync(ct));
        _ = Guard(() => LoadQueueAsync(ct));
        _ = Guard(() => LoadWatchNextAsync(ct));
        if (DataApi.Available) _ = Guard(() => LoadCommentsAsync(reset: true, ct));
    }

    void RecordHistory(bool force)
    {
        // nothing opened (still loading, failed, or waiting in the background): keep the saved position as it is
        if (_videoId.Length == 0 || Player.IsLive || Player.Duration <= TimeSpan.Zero) return;
        if (!force && !Player.IsPlaying) return;
        LocalLibrary.Record(_videoId, _title, _channelId, _channelTitle, Player.Position.TotalSeconds, Player.Duration.TotalSeconds, force);
    }

    async Task LoadChannelAsync(CancellationToken ct)
    {
        var ch = await Yt.Client.Channels.GetAsync(_channelId, ct);
        var avatar = Yt.BestThumb(ch.Thumbnails, 88);
        if (avatar != null)
        {
            ChannelAvatar.ProfilePicture = new BitmapImage(avatar) { DecodePixelWidth = 40 };
            SetTitle(_title, ImageIcon(avatar));
        }
    }

    async Task LoadAccountStateAsync(CancellationToken ct)
    {
        _subscriptionId = null;
        _rating = "none";
        UpdateSubscribeButton();
        UpdateRatingButtons();
        SubscriberText.Text = "";
        var acc = AuthService.Instance.Account;
        MyAvatar.DisplayName = acc?.Name ?? "";
        MyAvatar.ProfilePicture = acc?.Avatar is { } a ? new BitmapImage(a) { DecodePixelWidth = 40 } : null;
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

    // ---------- up next / autoplay ----------

    async Task LoadWatchNextAsync(CancellationToken ct)
    {
        _side.Clear();
        _related.Clear();
        try
        {
            var next = await InnerTube.WatchNextAsync(_videoId, ct);
            _relatedToken = next.RelatedContinuation;
            AddRelated(next.Related);
            SideHeader.Text = "Up next";
            _ytCommentsToken = next.CommentsToken;
            _commentsOff = next.CommentsOff;
            if (!DataApi.Available) _ = Guard(() => LoadCommentsAsync(reset: true, ct));
            if (next.LiveChatToken != null) _ = RunLiveChatAsync(next.LiveChatToken, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // fall back to the channel's other uploads
            Settings.Log("Related failed: " + ex.Message);
            SideHeader.Text = $"More from {_channelTitle}";
            var items = new List<object>();
            await foreach (var v in Yt.Client.Channels.GetUploadsAsync(_channelId, ct))
            {
                if (v.Id.Value == _videoId) continue;
                items.Add(Yt.FromPlaylistVideo(v));
                if (items.Count >= 20) break;
            }
            await DataApi.EnrichAsync(items, ct);
            AddRelated(items.Cast<VideoItem>());
            _relatedToken = null;
        }
        MoreRelated.Visibility = _relatedToken != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateNextState();
    }

    void AddRelated(IEnumerable<VideoItem> items)
    {
        foreach (var v in items)
        {
            _related.Add(v);
            _side.Add(v);
        }
    }

    async void MoreRelated_Click(object sender, RoutedEventArgs e)
    {
        if (_relatedToken == null) return;
        MoreRelated.IsEnabled = false;
        try
        {
            var (items, next) = await InnerTube.RelatedAsync(_videoId, _relatedToken, Cts.Token);
            _relatedToken = next;
            AddRelated(items);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("More related failed: " + ex.Message); _relatedToken = null; }
        MoreRelated.IsEnabled = true;
        MoreRelated.Visibility = _relatedToken != null ? Visibility.Visible : Visibility.Collapsed;
    }

    VideoItem? NextVideo(bool userRequested)
    {
        if (_queue.Count > 0 && _queueIndex >= 0)
        {
            if (_shuffle && _queue.Count > 1)
            {
                _shuffleNext ??= Enumerable.Range(0, _queue.Count).Where(i => i != _queueIndex).OrderBy(_ => Random.Shared.Next()).First();
                return _queue[_shuffleNext.Value];
            }
            if (_queueIndex + 1 < _queue.Count) return _queue[_queueIndex + 1];
            if (_loopList) return _queue[0];
        }
        if (!userRequested && !Settings.Current.Autoplay) return null;
        return _related.FirstOrDefault(v => LocalLibrary.GetProgress(v.Id) < 0.9 && !v.IsLive) ?? _related.FirstOrDefault();
    }

    bool NextIsInQueue => _queue.Count > 0 && (_shuffle || _loopList || _queueIndex + 1 < _queue.Count);

    void UpdateNextState()
    {
        Player.HasNext = NextVideo(userRequested: true) != null;
        Player.HasPrevious = _queueIndex > 0 || Frame?.CanGoBack == true;
    }

    void PlayNext(bool userRequested)
    {
        if (NextVideo(userRequested) is { } next) Go(next);
    }

    void PlayPrevious()
    {
        if (_queue.Count > 0 && _queueIndex > 0) Go(_queue[_queueIndex - 1]);
        else Shell.GoBack();
    }

    void Go(VideoItem v)
    {
        Player.HideUpNext();
        Shell.ContinuePlayback = true;
        Shell.Navigate(v.Route);
    }

    void Player_MediaEnded(object? sender, EventArgs e)
    {
        RecordHistory(true);
        if (NextIsInQueue && NextVideo(false) is { } inQueue) { Go(inQueue); return; } // playlists advance right away
        if (Settings.Current.Autoplay && NextVideo(false) is { } next)
            Player.ShowUpNext(next, 8, () => Go(next));
    }

    void Autoplay_Toggled(object sender, RoutedEventArgs e)
    {
        if (Settings.Current.Autoplay == AutoplaySwitch.IsOn) return;
        Settings.Current.Autoplay = AutoplaySwitch.IsOn;
        Settings.Save();
        UpdateNextState();
    }

    // ---------- playlist queue ----------

    async Task LoadQueueAsync(CancellationToken ct)
    {
        PlaylistCard.Visibility = Visibility.Collapsed;
        _queue = new();
        _queueIndex = -1;
        if (string.IsNullOrEmpty(_listId)) return;

        var (title, author, items) = await LoadPlaylistAsync(_listId, ct);
        _queue = items;
        _queueIndex = items.FindIndex(v => v.Id == _videoId);
        PlaylistTitle.Content = title;
        PlaylistSub.Text = Fmt.Join(author, _queueIndex >= 0 ? $"{_queueIndex + 1} / {items.Count}" : $"{items.Count} videos");
        QueueList.ItemsSource = items;
        LoopListButton.IsChecked = _loopList;
        ShuffleButton.IsChecked = _shuffle;
        PlaylistCard.Visibility = Visibility.Visible;
        if (_queueIndex >= 0)
        {
            QueueList.SelectedIndex = _queueIndex;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => QueueList.ScrollIntoView(items[_queueIndex], ScrollIntoViewAlignment.Leading));
        }
        UpdateNextState();
    }

    static readonly Dictionary<string, (string Title, string? Author, List<VideoItem> Items)> PlaylistCache = new();

    static async Task<(string Title, string? Author, List<VideoItem> Items)> LoadPlaylistAsync(string listId, CancellationToken ct)
    {
        if (PlaylistCache.TryGetValue(listId, out var cached)) return cached;
        var items = new List<VideoItem>();
        string title = "Playlist";
        string? author = null;
        try
        {
            var pl = await Yt.Client.Playlists.GetAsync(listId, ct);
            title = pl.Title;
            author = pl.Author?.ChannelTitle;
            await foreach (var v in Yt.Client.Playlists.GetVideosAsync(listId, ct))
            {
                var item = Yt.FromPlaylistVideo(v);
                items.Add(item);
                if (items.Count >= 500) break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && DataApi.Available)
        {
            // private playlist: read it through the signed-in account
            Settings.Log("Anonymous playlist read failed, using account: " + ex.Message);
            items.Clear();   // it may have stopped halfway
            string? token = null;
            do
            {
                var (page, next) = await DataApi.PlaylistItemsAsync(listId, token, ct);
                items.AddRange(page.OfType<VideoItem>());
                token = next;
            } while (token != null && items.Count < 500);
        }
        for (var i = 0; i < items.Count; i++) { items[i].PlaylistId = listId; items[i].PlaylistIndex = i; }
        var result = (title, author, items);
        if (items.Count > 0) PlaylistCache[listId] = result;
        return result;
    }

    void Queue_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VideoItem v && v.Id != _videoId) Go(v);
    }

    void QueueOptions_Click(object sender, RoutedEventArgs e)
    {
        _loopList = LoopListButton.IsChecked == true;
        _shuffle = ShuffleButton.IsChecked == true;
        _shuffleNext = null;
        UpdateNextState();
    }

    void PlaylistTitle_Click(object sender, RoutedEventArgs e)
    {
        if (_listId != null) Shell.Navigate(Routes.Playlist(_listId));
    }

    // ---------- comments ----------

    async Task LoadCommentsAsync(bool reset, CancellationToken ct)
    {
        var load = ++_commentsLoad;   // a newer load (sort change, sign-in) replaces this one
        if (reset) { _comments.Clear(); _commentsToken = null; }
        var signedIn = DataApi.Available;
        var allowed = signedIn && AuthService.Instance.CanComment;
        var canComment = allowed && !_apiCommentsDenied;   // (refused anyway: there's nothing to ask for, so no link either)
        var viaWeb = !canComment || _commentsViaWeb;   // without the permission, Google refuses reading them too
        CommentsSignIn.Content = signedIn ? "Allow FluentTube to post comments" : "Sign in to comment";
        CommentsSignIn.Visibility = allowed ? Visibility.Collapsed : Visibility.Visible;
        AddCommentRow.Visibility = canComment ? Visibility.Visible : Visibility.Collapsed;
#if TESTHOOKS
        _testBoxOffered |= canComment;
#endif
        SortButton.Visibility = !viaWeb ? Visibility.Visible : Visibility.Collapsed;
        CommentsStatus.Visibility = Visibility.Collapsed;
        MoreComments.Visibility = Visibility.Collapsed;

        if (viaWeb)
        {
            if (!signedIn) CommentsHeader.Text = "Comments";
            await LoadWebCommentsAsync(reset, load, ct);
            return;
        }

        if (reset)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var n = await DataApi.CommentCountAsync(_videoId, ct);
                    DispatcherQueue.TryEnqueue(() => CommentsHeader.Text = n is { } c ? $"{c:N0} Comments" : "Comments");
                }
                catch { }
            }, ct);
        }

        List<CommentItem> items;
        string? next;
        bool disabled;
        try { (items, next, disabled) = await DataApi.CommentsAsync(_videoId, _commentsToken, ct, _commentsNewest); }
        catch (Exception ex) when (ex is not OperationCanceledException and not Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            if (load != _commentsLoad) return;
            var reason = (ex as Google.GoogleApiException)?.Error?.Errors?.FirstOrDefault()?.Reason;
            Settings.Log($"Comments through the Data API failed ({reason ?? ex.GetType().Name}: {ex.Message}); reading them from youtube.com");
            if (reason is "insufficientPermissions" or "forbidden") _apiCommentsDenied = true;
            _commentsViaWeb = true;
            // the two sources page differently, so start over from the top
            await LoadCommentsAsync(reset: true, ct);
            return;
        }
        if (load != _commentsLoad) return;
        if (disabled)
        {
            CommentsStatus.Text = "Comments are turned off.";
            CommentsStatus.Visibility = Visibility.Visible;
            AddCommentRow.Visibility = SortButton.Visibility = Visibility.Collapsed;
            return;
        }
        foreach (var c in items) _comments.Add(c);
        _commentsToken = next;
        MoreComments.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
        if (_comments.Count == 0) { CommentsStatus.Text = "No comments yet."; CommentsStatus.Visibility = Visibility.Visible; }
    }

    /// <summary>Comments straight from youtube.com (top comments, with replies; no sign-in or quota).</summary>
    async Task LoadWebCommentsAsync(bool reset, int load, CancellationToken ct)
    {
        void Status(string text) { CommentsStatus.Text = text; CommentsStatus.Visibility = Visibility.Visible; }
        try
        {
            if (reset && _ytCommentsToken == null && !_commentsOff)
            {
                // the watch page's own request for this hasn't finished (or failed)
                var info = await InnerTube.WatchNextAsync(_videoId, ct);
                if (load != _commentsLoad) return;
                _ytCommentsToken = info.CommentsToken;
                _commentsOff = info.CommentsOff;
            }
            var token = reset ? _ytCommentsToken : _commentsToken;
            if (token == null)
            {
                if (_commentsOff) { Status("Comments are turned off."); AddCommentRow.Visibility = Visibility.Collapsed; }
                else if (reset) Status("Comments aren't available for this video.");
                return;
            }
            var (items, next) = await InnerTube.CommentsAsync(token, ct);
            if (load != _commentsLoad) return;
            foreach (var c in items) _comments.Add(c);
            _commentsToken = next;
            MoreComments.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
            if (_comments.Count == 0) Status("No comments yet.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (load != _commentsLoad) return;
            Settings.Log("Comments from youtube.com failed: " + ex.Message);
            Status("Couldn't load comments. Check your connection, then press F5.");
            if (!reset) MoreComments.Visibility = Visibility.Visible;   // try that page again
        }
    }

    // ---------- live chat ----------

    readonly ObservableCollection<ChatMessage> _chat = new();

    async Task RunLiveChatAsync(string token, CancellationToken ct)
    {
        ChatList.ItemsSource = _chat;
        ChatCard.Visibility = Visibility.Visible;
        string? cont = token;
        var errors = 0;
        while (cont != null && !ct.IsCancellationRequested)
        {
            var delay = 5000;
            try
            {
                var (messages, next, timeout) = await InnerTube.LiveChatAsync(cont, ct);
                errors = 0;
                cont = next ?? cont;
                delay = Math.Clamp(timeout, 1000, 10000);
                if (ChatPauseButton.IsChecked != true)
                {
                    foreach (var m in messages) _chat.Add(m);
                    while (_chat.Count > 300) _chat.RemoveAt(0);
                    if (_chat.Count > 0) ChatList.ScrollIntoView(_chat[^1]);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Settings.Log("Live chat: " + ex.Message);
                if (++errors >= 5) { ChatCard.Visibility = Visibility.Collapsed; return; }
            }
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
        }
    }

    void SortTop_Click(object sender, RoutedEventArgs e) { _commentsNewest = false; SortText.Text = "Top comments"; _ = Guard(() => LoadCommentsAsync(true, Cts.Token)); }
    void SortNewest_Click(object sender, RoutedEventArgs e) { _commentsNewest = true; SortText.Text = "Newest first"; _ = Guard(() => LoadCommentsAsync(true, Cts.Token)); }

    async void PostComment_Click(object sender, RoutedEventArgs e)
    {
        var text = CommentBox.Text.Trim();
        if (text.Length == 0) return;
        PostCommentButton.IsEnabled = false;
        try
        {
            await DataApi.PostCommentAsync(_videoId, text);
            CommentBox.Text = "";
            var acc = AuthService.Instance.Account;
            _comments.Insert(0, new CommentItem { Author = acc?.Name ?? "You", Avatar = acc?.Avatar, Text = text, Meta = "just now" });
            CommentsStatus.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { ReportError(ex); }
        finally { PostCommentButton.IsEnabled = true; }
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_videoId.Length == 0) return;
        _ = Guard(() => LoadAccountStateAsync(Cts.Token));
        _apiCommentsDenied = _commentsViaWeb = false;   // a new sign-in may allow it
        _ = Guard(() => LoadCommentsAsync(reset: true, Cts.Token));   // switches between account and youtube.com comments
    });

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        _nextIsWatch = e.SourcePageType == typeof(WatchPage);
        base.OnNavigatingFrom(e);
    }

    void HistoryTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => RecordHistory(false);

    protected override void Cleanup()
    {
        _historyTimer.Stop();
        _historyTimer.Tick -= HistoryTimer_Tick;   // a timer keeps its callbacks, and with them this page
        RecordHistory(true);
        // keep fullscreen/miniplayer when moving on to the next video, like YouTube
        if (!_nextIsWatch && App.MainWindow.Mode != WindowMode.Normal) App.MainWindow.SetMode(WindowMode.Normal);
        _nextIsWatch = false;
        App.MainWindow.ModeChanged -= OnWindowModeChanged;
        AuthService.Instance.StateChanged -= OnAuthChanged;
        Player.Dispose();
    }

    // ---------- description, chapters ----------

    [GeneratedRegex(@"(https?://[^\s]+)|(?<![\w:])((?:\d{1,2}:)?\d{1,2}:\d{2})(?![\w:])")]
    private static partial Regex LinkOrTime();

    [GeneratedRegex(@"^\W{0,3}((?:\d{1,2}:)?\d{1,2}:\d{2})\W*\s+(.+?)\s*$|^(.+?)\s+[-–—:|(\[]*\s*((?:\d{1,2}:)?\d{1,2}:\d{2})[)\]]?\s*$")]
    private static partial Regex ChapterLine();

    static TimeSpan ParseTime(string s)
    {
        var parts = s.Split(':').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).Reverse().ToArray();
        return TimeSpan.FromSeconds(parts[0] + parts[1] * 60 + (parts.Length > 2 ? parts[2] * 3600 : 0));
    }

    /// <summary>YouTube's rule: timestamps in the description starting at 0:00, at least 3, ascending.</summary>
    static List<(TimeSpan Start, string Title)> ParseChapters(string description)
    {
        var list = new List<(TimeSpan, string)>();
        foreach (var raw in description.Split('\n'))
        {
            var m = ChapterLine().Match(raw.Trim());
            if (!m.Success) continue;
            var (time, title) = m.Groups[1].Success ? (m.Groups[1].Value, m.Groups[2].Value) : (m.Groups[4].Value, m.Groups[3].Value);
            title = title.Trim(' ', '-', '–', '—', ':', '|', '•');
            if (title.Length == 0) continue;
            list.Add((ParseTime(time), title));
        }
        if (list.Count < 3 || list[0].Item1 != TimeSpan.Zero) return new();
        for (var i = 1; i < list.Count; i++) if (list[i].Item1 <= list[i - 1].Item1) return new();
        return list;
    }

    void ShowChapterChips(List<(TimeSpan Start, string Title)> chapters)
    {
        ChapterChips.Children.Clear();
        ChaptersPanel.Visibility = chapters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (start, title) in chapters)
        {
            var b = new Button
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Content = new StackPanel
                {
                    Spacing = 2,
                    MaxWidth = 180,
                    Children =
                    {
                        new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = Fmt.Duration(start), FontSize = 12, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] },
                    },
                },
            };
            b.Click += (_, _) => { Player.SeekTo(start); Player.Play(); Scroller.ChangeView(null, 0, null); };
            ChapterChips.Children.Add(b);
        }
    }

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
                var at = ParseTime(m.Value);
                link.Click += (_, _) => { Player.SeekTo(at); Player.Play(); Scroller.ChangeView(null, 0, null); };
            }
            p.Inlines.Add(link);
            last = m.Index + m.Length;
        }
        if (last < text.Length) p.Inlines.Add(new Run { Text = text[last..] });
        Description.Blocks.Add(p);
        _expanded = false;
        Description.MaxLines = 4;
        MoreButton.Content = "...more";
        MoreButton.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        _expanded = !_expanded;
        Description.MaxLines = _expanded ? 0 : 4;
        MoreButton.Content = _expanded ? "Show less" : "...more";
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

    void Share_Click(object sender, RoutedEventArgs e)
    {
        var secs = (int)Player.Position.TotalSeconds;
        var menu = new MenuFlyout();
        void Add(string text, string url)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = "" } };
            i.Click += async (_, _) => { CopyText(url); ShareText.Text = "Copied!"; await Task.Delay(1500); ShareText.Text = "Share"; };
            menu.Items.Add(i);
        }
        Add("Copy link", $"https://youtu.be/{_videoId}");
        if (secs > 0) Add($"Copy link at {Fmt.Duration(TimeSpan.FromSeconds(secs))}", $"https://youtu.be/{_videoId}?t={secs}");
        if (_listId != null) Add("Copy link with playlist", $"https://www.youtube.com/watch?v={_videoId}&list={_listId}");
        menu.ShowAt(ShareButton);
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var item = CurrentItem();
        var later = new ToggleMenuFlyoutItem { Text = "Watch later (on this PC)", IsChecked = LocalLibrary.IsInWatchLater(_videoId) };
        later.Click += (_, _) => { if (later.IsChecked) LocalLibrary.AddToWatchLater(item); else LocalLibrary.RemoveFromWatchLater(_videoId); };
        menu.Items.Add(later);
        menu.Items.Add(new MenuFlyoutSeparator());

        if (DataApi.Available)
        {
            try
            {
                var (playlists, _) = await DataApi.MyPlaylistsAsync(null, Cts.Token);
                foreach (var pl in playlists.OfType<PlaylistCardItem>())
                {
                    var add = new MenuFlyoutItem { Text = pl.Title, Icon = new FontIcon { Glyph = "" } };
                    add.Click += async (_, _) => await AddToPlaylistAsync(pl.Id, pl.Title);
                    menu.Items.Add(add);
                }
            }
            catch (Exception ex) { ReportError(ex); }
            var create = new MenuFlyoutItem { Text = "New playlist…", Icon = new FontIcon { Glyph = "" } };
            create.Click += async (_, _) => await CreatePlaylistAsync();
            menu.Items.Add(create);
        }
        else
        {
            var signIn = new MenuFlyoutItem { Text = "Sign in to save to your YouTube playlists" };
            signIn.Click += async (_, _) => await AuthUi.SignInAsync(XamlRoot);
            menu.Items.Add(signIn);
        }
        menu.ShowAt(SaveButton);
    }

    VideoItem CurrentItem() => new()
    {
        Id = _videoId, Title = _title, ChannelId = _channelId, ChannelTitle = _channelTitle,
        Thumbnail = VideoItem.ThumbFor(_videoId), Duration = Fmt.Duration(Player.Duration),
    };

    async Task AddToPlaylistAsync(string playlistId, string title)
    {
        try
        {
            await DataApi.AddToPlaylistAsync(playlistId, _videoId);
            PlaylistCache.Remove(playlistId);
            ShowToast($"Saved to {title}");
        }
        catch (Exception ex) { ReportError(ex); }
    }

    async Task CreatePlaylistAsync()
    {
        var name = new TextBox { Header = "Name", PlaceholderText = "My playlist" };
        var privacy = new ComboBox { Header = "Visibility", ItemsSource = new[] { "Private", "Unlisted", "Public" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "New playlist",
            Content = new StackPanel { Spacing = 12, MinWidth = 320, Children = { name, privacy } },
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(name.Text)) return;
        try
        {
            var id = await DataApi.CreatePlaylistAsync(name.Text.Trim(), ((string)privacy.SelectedItem).ToLowerInvariant());
            await AddToPlaylistAsync(id, name.Text.Trim());
        }
        catch (Exception ex) { ReportError(ex); }
    }

    async void ShowToast(string text)
    {
        ShareText.Text = "Share";
        var tip = new TeachingTip { Title = text, Target = SaveButton, IsLightDismissEnabled = true, PreferredPlacement = TeachingTipPlacementMode.Top };
        Root.Children.Add(tip);
        tip.IsOpen = true;
        await Task.Delay(2500);
        tip.IsOpen = false;
        Root.Children.Remove(tip);
    }

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.AllowCommentsAsync(XamlRoot);

    void MoreComments_Click(object sender, RoutedEventArgs e) => _ = Guard(() => LoadCommentsAsync(reset: false, Cts.Token));

    // ---------- layout: default / theater / fullscreen / miniplayer ----------

    void ToggleMode(WindowMode mode)
    {
        var w = App.MainWindow;
        w.SetMode(w.Mode == mode ? WindowMode.Normal : mode, _title);
    }

    void ToggleTheater()
    {
        Settings.Current.TheaterMode = !Settings.Current.TheaterMode;
        Settings.Save();
        ApplyLayout();
    }

    void OnWindowModeChanged(object? sender, EventArgs e) => ApplyLayout();

    bool PlayerOnly => App.MainWindow.Mode != WindowMode.Normal && Shell == App.MainWindow.ActiveShell;

    void Root_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyLayout();

    void PlayerHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) >= 0.5) SizePlayer();
    }

    void ApplyLayout()
    {
        if (Frame?.Tag is not TabShell) return;
        var playerOnly = PlayerOnly;
        var theater = Settings.Current.TheaterMode && !playerOnly;
        var wide = Root.ActualWidth >= 1100;

        Player.IsFullscreen = App.MainWindow.Mode == WindowMode.Fullscreen && playerOnly;
        Player.IsMini = App.MainWindow.Mode == WindowMode.Mini && playerOnly;
        Player.IsTheater = theater;

        Layout.Padding = playerOnly ? new Thickness(0) : new Thickness(24, theater ? 0 : 16, 24, 32);
        Layout.MaxWidth = playerOnly || theater ? double.PositiveInfinity : 1760;
        Player.SetCorners(playerOnly || theater ? 0 : 12);
        PlayerHost.Margin = theater ? new Thickness(-24, 0, -24, 8) : new Thickness(0);
        InfoColumn.Visibility = SidePanel.Visibility = playerOnly ? Visibility.Collapsed : Visibility.Visible;

        // player position
        Grid.SetColumnSpan(PlayerHost, playerOnly || theater || !wide ? 2 : 1);
        Grid.SetColumnSpan(Glow, Grid.GetColumnSpan(PlayerHost));
        Glow.Visibility = playerOnly ? Visibility.Collapsed : Visibility.Visible;
        // side panel: right column next to the player (default), next to the info (theater), or below (narrow)
        SideColumn.Width = wide && !playerOnly ? new GridLength(402) : new GridLength(0);
        Grid.SetColumnSpan(InfoColumn, wide ? 1 : 2);
        if (wide)
        {
            Grid.SetColumn(SidePanel, 1);
            Grid.SetRow(SidePanel, theater ? 1 : 0);
            Grid.SetRowSpan(SidePanel, theater ? 1 : 2);
        }
        else
        {
            Grid.SetColumn(SidePanel, 0);
            Grid.SetRow(SidePanel, 2);
            Grid.SetRowSpan(SidePanel, 1);
        }

        Scroller.VerticalScrollMode = playerOnly ? ScrollMode.Disabled : ScrollMode.Enabled;
        Scroller.VerticalScrollBarVisibility = playerOnly ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        if (playerOnly) Scroller.ChangeView(null, 0, null, true);
        SizePlayer();
    }

    void SizePlayer()
    {
        if (PlayerOnly)
        {
            PlayerHost.Height = Root.ActualHeight;
            return;
        }
        var w = PlayerHost.ActualWidth;
        if (w <= 0) return;
        var maxH = Settings.Current.TheaterMode ? Root.ActualHeight * 0.78 : Math.Max(240, Root.ActualHeight * 0.8);
        PlayerHost.Height = Math.Min(w * 9 / 16, maxH);
        Glow.SetPlayerSize(w, PlayerHost.Height);
    }

    // ---------- keyboard (YouTube's shortcuts) ----------

    public bool HandleCtrlKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Left: Player.SeekChapter(-1); return true;
            case VirtualKey.Right: Player.SeekChapter(1); return true;
            default: return false;
        }
    }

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
            case VirtualKey.F: ToggleMode(WindowMode.Fullscreen); return true;
            case VirtualKey.I: ToggleMode(WindowMode.Mini); return true;
            case VirtualKey.T: ToggleTheater(); return true;
            case VirtualKey.M: Player.ToggleMute(); return true;
            case VirtualKey.C: Player.ToggleCaptions(); return true;
            case (VirtualKey)187: case VirtualKey.Add: Player.ChangeCaptionSize(1); return true;        // + : bigger captions
            case (VirtualKey)189: case VirtualKey.Subtract: Player.ChangeCaptionSize(-1); return true;  // - : smaller captions
            case VirtualKey.N when shift: PlayNext(userRequested: true); return true;
            case VirtualKey.P when shift: PlayPrevious(); return true;
            case (VirtualKey)188 when shift: Player.ChangeSpeed(-1); return true;  // <
            case (VirtualKey)190 when shift: Player.ChangeSpeed(1); return true;   // >
            case (VirtualKey)188: Player.FrameStep(-1); return true;               // ,
            case (VirtualKey)190: Player.FrameStep(1); return true;                // .
            case VirtualKey.Up when PlayerOnly: Player.ChangeVolume(5); return true;
            case VirtualKey.Down when PlayerOnly: Player.ChangeVolume(-5); return true;
            case VirtualKey.Home: Player.SeekTo(TimeSpan.Zero); return true;
            case VirtualKey.End: Player.SeekToPercent(10); return true;
            case >= VirtualKey.Number0 and <= VirtualKey.Number9 when !shift: Player.SeekToPercent(key - VirtualKey.Number0); return true;
            case >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9: Player.SeekToPercent(key - VirtualKey.NumberPad0); return true;
            default: return false;
        }
    }

#if TESTHOOKS
    bool _testBoxOffered;
    public object TestComments() => new
    {
        offered = _testBoxOffered,
        link = CommentsSignIn.Visibility == Visibility.Visible ? CommentsSignIn.Content as string : null,
        box = AddCommentRow.Visibility == Visibility.Visible,
        count = _comments.Count,
    };
#endif
}
