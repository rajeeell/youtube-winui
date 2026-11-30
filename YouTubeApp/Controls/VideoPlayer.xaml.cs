using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Storage.Streams;
using YoutubeExplode.Videos.ClosedCaptions;
using YoutubeExplode.Videos.Streams;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Controls;

/// <summary>
/// Native (Media Foundation) YouTube player with YouTube's controls: captions, quality, speed, chapters,
/// autoplay countdown, theater/miniplayer/fullscreen and Windows media keys.
/// YouTube serves HD video and audio as separate streams, so this drives two MediaPlayers locked to one
/// MediaTimelineController clock. Falls back to a single combined stream, and uses HLS for live streams.
/// </summary>
public sealed partial class VideoPlayer : UserControl
{
    sealed record Quality(string Label, int Height, List<IVideoStreamInfo> Candidates);

    static readonly double[] Speeds = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0];

    MediaPlayer? _video, _audio;
    MediaTimelineController? _clock;
    bool _synced, _live, _wantPlay, _autoPaused, _ended, _updatingSlider, _disposed, _opening, _muted, _recovering;
    volatile bool _vBuf, _aBuf;
    DateTime _stallStart, _lastSeek, _lastSmtcTimeline, _watchSince = DateTime.UtcNow;
    TimeSpan _watchPos;
    double _pendingSeek = -1, _rate = 1.0;

    readonly DispatcherQueueTimer _tick, _hide, _seekDebounce, _flashTimer, _upNextTimer;
    CancellationTokenSource _loadCts = new();

    string? _videoId;
    bool _isLiveHint;
    StreamManifest? _manifest;
    IStreamInfo? _audioStream;
    IVideoStreamInfo? _currentVideoStream;
    bool _retrySame;   // nothing wrong with this stream: the decoder stumbled while opening it
    readonly HashSet<string> _badStreams = new();
    readonly List<ChunkCache> _caches = new();
    List<Quality> _qualities = new();
    Quality? _current;

    // captions
    ClosedCaptionManifest? _ccManifest;
    ClosedCaptionTrack? _ccTrack;
    string _ccLabel = "Off";
    string? _lastCaption;

    // chapters
    List<(TimeSpan Start, string Title)> _chapters = new();

    // up next
    int _upNextLeft;
    Action? _upNextPlay;

    // Windows media overlay / keyboard media keys
    SystemMediaTransportControls? _smtc;
    string _title = "", _channel = "";
    Uri? _thumb;
    bool _hasNext, _hasPrevious;

    public event EventHandler? FullscreenToggleRequested;
    public event EventHandler? TheaterToggleRequested;
    public event EventHandler? MiniToggleRequested;
    public event EventHandler? NextRequested;
    public event EventHandler? PreviousRequested;
    public event EventHandler? MediaEnded;
    public event EventHandler? AutoplayChanged;

    public bool Loop { get; set; }

    public VideoPlayer()
    {
        InitializeComponent();
#if TESTHOOKS
        TestHooks.Track(this);
#endif
        _tick = Timer(100, true, Tick);
        _hide = Timer(3000, false, () => { if (_wantPlay) ShowControls(false); });
        _seekDebounce = Timer(150, false, () => { if (_pendingSeek >= 0) { SeekTo(TimeSpan.FromSeconds(_pendingSeek)); _pendingSeek = -1; } });
        _flashTimer = Timer(450, false, () => FlashBadge.Opacity = 0);
        _upNextTimer = Timer(1000, true, UpNextTick);

        _updatingSlider = true;
        VolumeSlider.Value = Math.Round(Settings.Current.Volume * 100);
        _updatingSlider = false;
        _rate = Array.IndexOf(Speeds, Settings.Current.DefaultSpeed) >= 0 ? Settings.Current.DefaultSpeed : 1.0;
        CaptionStyleChanged += OnCaptionStyleChanged;

        // the slider swallows pointer events, so listen with handledEventsToo
        SeekArea.AddHandler(PointerMovedEvent, new PointerEventHandler(SeekArea_PointerMoved), true);
        SeekArea.AddHandler(PointerExitedEvent, new PointerEventHandler(SeekArea_PointerExited), true);
    }

    // Media players, clocks and timers are Windows objects: they hold on to the callbacks given to them, and those hold
    // this player and its page. The garbage collector can't see through that, so nothing would ever be freed. Every
    // callback is therefore taken back, when the media is closed or when the player itself is.
    readonly List<Action> _unhookMedia = new();
    readonly List<Action> _unhookOnDispose = new();

    static void RunAll(List<Action> actions)
    {
        var now = actions.ToArray();
        actions.Clear();
        foreach (var a in now) try { a(); } catch { /* already gone */ }
    }

    DispatcherQueueTimer Timer(int ms, bool repeat, Action a)
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(ms);
        t.IsRepeating = repeat;
        Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object> tick = (_, _) => a();
        t.Tick += tick;
        _unhookOnDispose.Add(() => { t.Stop(); t.Tick -= tick; });
        return t;
    }

    // ================= public API =================

    public TimeSpan Position => _video == null ? _pending?.Start ?? TimeSpan.Zero : _synced && _clock != null ? _clock.Position : _video.PlaybackSession.Position;
    public bool IsLive => _live;
    public bool IsPlaying => _wantPlay;

    public TimeSpan Duration
    {
        get
        {
            if (_video == null) return TimeSpan.Zero;
            if (_synced && _clock?.Duration is { } d) return d;
            return _video.PlaybackSession.NaturalDuration;
        }
    }

    public bool IsFullscreen { set => FullscreenIcon.Glyph = value ? "" : ""; }
    public bool IsTheater { set => ToolTipService.SetToolTip(TheaterButton, value ? "Default view (t)" : "Theater mode (t)"); }
    public bool IsMini
    {
        set
        {
            MiniIcon.Glyph = value ? "" : "";
            ToolTipService.SetToolTip(MiniButton, value ? "Expand (i)" : "Miniplayer (i)");
        }
    }

    public bool HasNext
    {
        set
        {
            _hasNext = value;
            NextButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (_smtc != null) _smtc.IsNextEnabled = value;
        }
    }

    public bool HasPrevious
    {
        set
        {
            _hasPrevious = value;
            if (_smtc != null) _smtc.IsPreviousEnabled = value;
        }
    }

    /// <summary>Title/channel/thumbnail for the Windows media overlay.</summary>
    public void SetInfo(string title, string channel, Uri? thumbnail)
    {
        _title = title;
        _channel = channel;
        _thumb = thumbnail;
        UpdateSmtcDisplay();
    }

    public void SetChapters(List<(TimeSpan Start, string Title)> chapters)
    {
        _chapters = chapters;
        DrawChapterMarks();
    }

    (string Id, bool Live, TimeSpan Start)? _pending;
    readonly List<DateTime> _recoveries = new();

    /// <summary>A video loaded in a background tab waits here until its tab is shown (like a browser).</summary>
    public void StartIfPending()
    {
        if (_pending is not { } p) return;
        _pending = null;
        _ = LoadAsync(p.Id, p.Live, p.Start);
    }

    /// <summary>The window is going to the tray: stop, or don't start, playing.</summary>
    public void Suspend()
    {
        HideUpNext();
        if (_opening && _videoId != null) _ = LoadAsync(_videoId, _isLiveHint, _video == null ? _loadStart : Position, autoPlay: false);
        else Pause();
    }

    TimeSpan _loadStart;
    TimeSpan _lastPos;      // where the viewer really is; a failed player reports 0
    int? _pickedHeight;     // quality picked for this video, kept when it has to reconnect

    /// <summary>Loads the same video again (after a failure), keeping whether it was playing.</summary>
    Task ReloadAsync(TimeSpan at, bool play)
    {
        if (_videoId == null) return Task.CompletedTask;
        Yt.ForgetManifest(_videoId);   // its links may be what stopped working
        return LoadAsync(_videoId, _isLiveHint, at, play);
    }

    public async Task LoadAsync(string videoId, bool isLive, TimeSpan start, bool autoPlay = true)
    {
        if (_disposed) return;
        var newVideo = videoId != _videoId;
        _videoId = videoId;
        _isLiveHint = isLive;
        _loadStart = start;
        _lastPos = start;
        if (newVideo) { if (_ambient != null) { _ambient.Reset(); StopAmbient(keepPicture: false); } _badStreams.Clear(); _recoveries.Clear(); _pickedHeight = null; }
        _loadCts.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        Poster.Source = new BitmapImage(new Uri($"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg"));
        Poster.Visibility = Visibility.Visible;
        ShowError(null);
        // nothing of the previous video may stay behind (Shorts reuse one player)
        TearDown();
        _live = _ended = false;
        _qualities.Clear();
        _current = null;
        _audioTracks = [];
        _liveVariants = [];
        _liveCurrent = null;
        LiveBadge.Visibility = HdBadge.Visibility = Visibility.Collapsed;
        SeekArea.Visibility = Visibility.Visible;
        TimeText.Text = "0:00 / 0:00";
        UpdateAudioButton();
        if (!autoPlay)
        {
            StopAmbient(keepPicture: false);
            // don't open streams or decoders for a tab you're not looking at
            _pending = (videoId, isLive, start);
            _wantPlay = false;
            SetOpening(false);
            UpdatePlayIcon();
            return;
        }
        _pending = null;
        HideUpNext();
        SetOpening(true);
        _ = LoadCaptionsAsync(videoId, ct);
        try
        {
            if (isLive)
            {
                var hls = await Yt.Client.Videos.Streams.GetHttpLiveStreamUrlAsync(videoId, ct);
                await OpenLiveAsync(hls, ct);
                return;
            }

            for (var attempt = 1; ; attempt++)
            {
                try { _manifest = await Yt.ManifestAsync(videoId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException and not HttpRequestException)
                {
                    // no regular streams for this video: some only have an HLS stream
                    Settings.Log($"Manifest failed ({ex.GetType().Name}: {ex.Message.Split('\n')[0]}); trying HLS");
                    var hls = await Yt.Client.Videos.Streams.GetHttpLiveStreamUrlAsync(videoId, ct);
                    await OpenLiveAsync(hls, ct);
                    return;
                }
                BuildQualities(_manifest);
                var preferred = _qualities.FirstOrDefault(q => q.Height <= (_pickedHeight ?? Settings.Current.PreferredQuality)) ?? _qualities.LastOrDefault();
                var began = DateTime.UtcNow;
                if (preferred != null && _audioStream != null && await OpenQualityAsync(preferred, start, play: true, ct)) return;
                ct.ThrowIfCancellationRequested();
                if (await OpenMuxedAsync(start, ct)) return;
                ct.ThrowIfCancellationRequested();
                // refused right away: the links may have gone stale, so get new ones once
                if (attempt == 1 && DateTime.UtcNow - began < TimeSpan.FromSeconds(15))
                {
                    Yt.ForgetManifest(videoId);
                    _badStreams.Clear();
                    continue;
                }
                ShowError("This video can't be played. It may be age-restricted, private, or blocked in your region.");
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Settings.Log("Player load: " + ex);
            Yt.ForgetManifest(videoId);
            ShowError(ex is HttpRequestException ? "YouTube didn't respond. Check your connection and try again." : ex.Message.Split('\n')[0]);
        }
        finally
        {
            if (!ct.IsCancellationRequested) SetOpening(false);
        }
    }

    public void TogglePlay() { if (_wantPlay) Pause(); else Play(); }

    public void Play()
    {
        if (_video == null) { StartIfPending(); return; }
        HideUpNext();
        if (_ended) { _ended = false; SeekTo(TimeSpan.Zero); }
        _wantPlay = true;
        if (_synced && _clock != null)
        {
            if (_clock.State != MediaTimelineControllerState.Running) _clock.Resume();
        }
        else { _video.Play(); if (_liveDual) _audio?.Play(); }
        UpdatePlayIcon();
        PokeControls();
    }

    public void Pause()
    {
        if (_video == null) return;
        _wantPlay = false;
        _autoPaused = false;
        if (_synced && _clock != null) _clock.Pause();
        else { _video.Pause(); if (_liveDual) _audio?.Pause(); }
        UpdatePlayIcon();
        ShowControls(true);
    }

    public void SeekBy(double seconds)
    {
        SeekTo(Position + TimeSpan.FromSeconds(seconds));
        if (Math.Abs(seconds) >= 1) Flash(seconds < 0 ? "" : "", $"{Math.Abs(seconds):0} seconds");
    }

    public void SeekTo(TimeSpan t)
    {
        if (_video == null || _live) return;
        var dur = Duration;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (dur > TimeSpan.Zero && t > dur) t = dur - TimeSpan.FromSeconds(0.5);
        if (_ended) { _ended = false; }
        HideUpNext();
        _lastSeek = DateTime.UtcNow;
        _lastPos = t;
        if (_synced && _clock != null) _clock.Position = t;
        else _video.PlaybackSession.Position = t;
        AmbientTick();   // the light jumps along right away
        PokeControls();
    }

    public void SeekToPercent(int tenths)
    {
        var dur = Duration;
        if (dur > TimeSpan.Zero) SeekTo(TimeSpan.FromSeconds(dur.TotalSeconds * tenths / 10.0));
    }

    /// <summary>Ctrl+arrows, like YouTube: next chapter, or back to this one's start (the one before, if already there).</summary>
    public void SeekChapter(int direction)
    {
        if (_video == null || _live) return;
        if (_chapters.Count < 2) { Flash(direction < 0 ? "" : "", "No chapters"); return; }
        // pressed several times in a row: go on from where the last press went, not from where playback has got to
        var pos = DateTime.UtcNow - _lastSeek < TimeSpan.FromSeconds(1) ? _lastPos : Position;
        var target = direction > 0
            ? _chapters.FindIndex(c => c.Start > pos + TimeSpan.FromMilliseconds(250))
            : _chapters.FindLastIndex(c => c.Start < pos - TimeSpan.FromSeconds(2));
        if (direction < 0 && target < 0) target = 0;
        if (target < 0) return;   // already in the last chapter
        SeekTo(_chapters[target].Start);
        Flash(direction < 0 ? "" : "", $"{target + 1} / {_chapters.Count}");
    }

    public void FrameStep(int direction)
    {
        if (_wantPlay) Pause();
        SeekTo(Position + TimeSpan.FromSeconds(direction / 30.0));
    }

    public void ChangeSpeed(int direction)
    {
        var i = Array.IndexOf(Speeds, _rate);
        if (i < 0) i = 3;
        SetRate(Speeds[Math.Clamp(i + direction, 0, Speeds.Length - 1)]);
        Flash("", _rate == 1 ? "Normal" : $"{_rate}x");
    }

    public void ToggleMute()
    {
        _muted = !_muted;
        ApplyVolume();
        Flash(_muted ? "" : "", null);
    }

    public void ChangeVolume(double delta)
    {
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);
        Flash("", $"{VolumeSlider.Value:0}%");
    }

    public void ToggleCaptions()
    {
        if (_ccTrack != null) _ = SetCaptionTrackAsync(null, null);
        else if (PickDefaultTrack() is { } t) _ = SetCaptionTrackAsync(t, Label(t));
        else Flash("", "No captions");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadCts.Cancel();
        _tick.Stop();
        _hide.Stop();
        _seekDebounce.Stop();
        _upNextTimer.Stop();
        _flashTimer.Stop();
        CaptionStyleChanged -= OnCaptionStyleChanged;
        TearDown();
        RunAll(_unhookOnDispose);
        if (_ambient != null) { _ambient.CornersChanged = null; _ambient = null; }
        _ambientVisible = null;
        _upNextPlay = null;
        _manifest = null;
        Poster.Source = null;
        PreviewImage.Source = null;
        UpNextThumb.ImageSource = null;
        _sheets.Clear();
    }

    // ================= up next =================

    public void ShowUpNext(VideoItem next, int seconds, Action play)
    {
        _upNextPlay = play;
        _upNextLeft = seconds;
        UpNextTitle.Text = next.Title;
        UpNextChannel.Text = next.ChannelTitle;
        UpNextThumb.ImageSource = next.Thumbnail != null ? new BitmapImage(next.Thumbnail) { DecodePixelWidth = 160 } : null;
        UpNextCountdown.Text = $"Up next in {seconds}";
        UpNextPanel.Visibility = Visibility.Visible;
        _upNextTimer.Start();
    }

    void UpNextTick()
    {
        _upNextLeft--;
        UpNextCountdown.Text = $"Up next in {Math.Max(0, _upNextLeft)}";
        if (_upNextLeft <= 0)
        {
            var play = _upNextPlay;
            HideUpNext();
            play?.Invoke();
        }
    }

    public void HideUpNext()
    {
        _upNextTimer.Stop();
        _upNextPlay = null;
        UpNextPanel.Visibility = Visibility.Collapsed;
    }

    void UpNextCancel_Click(object sender, RoutedEventArgs e) => HideUpNext();
    void UpNextPlay_Click(object sender, RoutedEventArgs e) { var p = _upNextPlay; HideUpNext(); p?.Invoke(); }

    // ================= opening media =================

    // Media Foundation plays YouTube's VP9/WebM video-only streams reliably; its fragmented-MP4
    // (H.264/AV1) video-only streams often end instantly, so those are fallbacks.
    static int CodecRank(IVideoStreamInfo s)
    {
        var c = s.VideoCodec.ToLowerInvariant();
        if (c.StartsWith("vp9") || c.StartsWith("vp09")) return 0;
        if (c.StartsWith("avc1")) return 1;
        if (c.StartsWith("av01")) return 2;
        return 3;
    }

    void BuildQualities(StreamManifest m)
    {
        _qualities = m.GetVideoOnlyStreams()
            .GroupBy(s => s.VideoQuality.Label)
            .Select(g => new Quality(g.Key, g.First().VideoQuality.MaxHeight,
                g.OrderBy(CodecRank).ThenByDescending(s => s.Bitrate.BitsPerSecond).Cast<IVideoStreamInfo>().ToList()))
            .OrderByDescending(q => q.Height).ThenByDescending(q => q.Label)
            .ToList();

        // Dubbed videos carry 20+ audio languages: group the streams by language and rank them, never
        // trusting list order or bitrate.
        SetAudioTracks(m.GetAudioOnlyStreams()
            .GroupBy(s => $"{s.AudioLanguage?.Code}|{AudioLanguage.Kind(s.Url)}")
            .Select(g => MakeTrack(g.Key, g.ToList())));
        _audioStream = CurrentTrack?.Stream;
    }

    // ================= audio language =================

    sealed record AudioTrack(string Key, string Code, string Label, int Rank, IStreamInfo? Stream);

    List<AudioTrack> _audioTracks = new();
    string? _audioKey, _audioChosenFor;

    AudioTrack? CurrentTrack => _audioTracks.FirstOrDefault(t => t.Key == _audioKey) ?? _audioTracks.FirstOrDefault();

    void SetAudioTracks(IEnumerable<AudioTrack> tracks)
    {
        _audioTracks = tracks.OrderBy(t => t.Rank).ThenBy(t => t.Label, StringComparer.CurrentCulture).ToList();
        if (_audioChosenFor != _videoId || _audioTracks.All(t => t.Key != _audioKey)) _audioKey = null; // a pick lasts for that video
        _audioKey = CurrentTrack?.Key;
        if (_audioTracks.Count > 1) Settings.Log($"Audio for {_videoId}: {CurrentTrack?.Label} (of {_audioTracks.Count})");
        UpdateAudioButton();
    }

    static AudioTrack MakeTrack(string key, List<AudioOnlyStreamInfo> streams)
    {
        var first = streams[0];
        var kind = AudioLanguage.Kind(first.Url);
        var (code, name) = (first.AudioLanguage?.Code, first.AudioLanguage?.Name);
        var best = streams.Where(a => a.Container == Container.Mp4 && a.AudioCodec.StartsWith("mp4a.40.2")).MaxBy(a => a.Bitrate.BitsPerSecond)
                   ?? streams.Where(a => a.Container == Container.Mp4).MaxBy(a => a.Bitrate.BitsPerSecond)
                   ?? streams.MaxBy(a => a.Bitrate.BitsPerSecond);
        return new AudioTrack(key, code ?? "", AudioLanguage.Label(code, name, kind),
            AudioLanguage.Rank(code, name, kind, first.IsAudioLanguageDefault, Settings.Current.AudioLanguage), best);
    }

    void UpdateAudioButton()
    {
        AudioButton.Visibility = _audioTracks.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        AudioText.Text = AudioLanguage.Base(CurrentTrack?.Code).ToUpperInvariant();
        ToolTipService.SetToolTip(AudioButton, "Audio: " + CurrentTrack?.Label);
    }

    /// <summary>The language list: this video's tracks, then what to do for every other video.</summary>
    void FillAudioMenu(IList<MenuFlyoutItemBase> items)
    {
        var current = CurrentTrack;
        foreach (var t in _audioTracks)
        {
            var item = new RadioMenuFlyoutItem { Text = t.Label, GroupName = "audio", IsChecked = t.Key == current?.Key };
            item.Click += async (_, _) => await SwitchAudioTrackAsync(t);
            items.Add(item);
        }
        items.Add(new MenuFlyoutSeparator());
        var original = new ToggleMenuFlyoutItem { Text = "Always start in the original language", IsChecked = Settings.Current.AudioLanguage == AudioLanguage.Original };
        original.Click += (_, _) => Prefer(AudioLanguage.Original);
        items.Add(original);
        if (current is { Code.Length: > 0 })
        {
            var code = AudioLanguage.Base(current.Code);
            var always = new ToggleMenuFlyoutItem
            {
                Text = $"Always start in {System.Text.RegularExpressions.Regex.Replace(current.Label, @" \([^)]*\)", "")} when available",
                IsChecked = Settings.Current.AudioLanguage == code,
            };
            always.Click += (_, _) => Prefer(code);
            items.Add(always);
        }
        void Prefer(string code) { Settings.Current.AudioLanguage = code; Settings.Save(); }
    }

    void Audio_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        FillAudioMenu(menu.Items);
        menu.ShowAt(AudioButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
        _hide.Stop();
    }

    async Task SwitchAudioTrackAsync(AudioTrack track)
    {
        if (track.Key == _audioKey || _opening) return;
        var before = _audioKey;
        _audioKey = track.Key;
        _audioChosenFor = _videoId;
        var ct = _loadCts.Token;
        SetOpening(true);
        try
        {
            bool ok;
            if (_liveCurrent is { } live) ok = await OpenLiveDualAsync(live, ct);
            else if (_current is { } quality && track.Stream != null)
            {
                _audioStream = track.Stream;
                ok = await OpenQualityAsync(quality, Position, _wantPlay, ct);
            }
            else ok = false;
            if (ct.IsCancellationRequested) return;
            if (ok) Flash("", track.Label);
            else
            {
                Settings.Log($"Couldn't switch {_videoId} to {track.Label}");
                _audioKey = before;
                _audioStream = CurrentTrack?.Stream;
                ShowError($"Couldn't switch to {track.Label}.");
            }
            UpdateAudioButton();
        }
        catch (OperationCanceledException) { }
        finally { if (!ct.IsCancellationRequested) SetOpening(false); }
    }

    async Task<bool> OpenQualityAsync(Quality start, TimeSpan position, bool play, CancellationToken ct)
    {
        // Try the requested quality, then fall back to lower ones (e.g. if a codec isn't installed).
        foreach (var q in _qualities.SkipWhile(q => q != start))
        {
            foreach (var candidate in q.Candidates.Where(c => !_badStreams.Contains(c.Url)))
            {
                ct.ThrowIfCancellationRequested();
                var opened = false;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    _retrySame = false;
                    opened = await OpenSyncedAsync(candidate, _audioStream!, position, play, ct);
                    if (opened || !_retrySame) break;
                    ct.ThrowIfCancellationRequested();
                }
                if (opened)
                {
                    _currentVideoStream = candidate;
                    _current = q;
                    HdText.Text = q.Height >= 2160 ? "4K" : q.Height >= 1440 ? "HD" : "HD";
                    HdBadge.Visibility = q.Height >= 720 ? Visibility.Visible : Visibility.Collapsed;
                    Settings.Log($"Playing {_videoId} {q.Label} {candidate.VideoCodec}");
                    return true;
                }
                Settings.Log($"Stream failed: {q.Label} {candidate.VideoCodec}");
            }
        }
        return false;
    }

    async Task<bool> OpenSyncedAsync(IStreamInfo videoStream, IStreamInfo audioStream, TimeSpan position, bool play, CancellationToken ct)
    {
        TearDown();
        var clock = new MediaTimelineController();
        var v = CreatePlayer(clock, isVideo: true);
        var a = CreatePlayer(clock, isVideo: false);
        var vOpen = WaitOpenedAsync(v);
        var aOpen = WaitOpenedAsync(a);
        v.Source = SourceFor(videoStream, isVideo: true);
        a.Source = SourceFor(audioStream, isVideo: false);
        _video = v; _audio = a; _clock = clock; _synced = true; _live = false;
        Element.SetMediaPlayer(v);

        var results = await Task.WhenAll(vOpen, aOpen);
        if (ct.IsCancellationRequested || _video != v) { if (_video == v) TearDown(); return false; }
        if (!results[0] || !results[1]) { TearDown(); return false; }

        var dur = v.PlaybackSession.NaturalDuration;
        if (dur > TimeSpan.Zero) clock.Duration = dur;
        clock.ClockRate = _rate;
        Windows.Foundation.TypedEventHandler<MediaTimelineController, object> onClockEnded = (_, _) => DispatcherQueue.TryEnqueue(OnEnded);
        clock.Ended += onClockEnded;
        _unhookMedia.Add(() => clock.Ended -= onClockEnded);
        // Go to the right spot before running: Start() would play a moment of 0:00 first. Jumping while the decoder is
        // still warming up can break it, and it shows within milliseconds. So: wait a moment, jump, and make sure it
        // survived while the picture is still covered. If not, the caller opens it again and nobody notices.
        if (position > TimeSpan.FromSeconds(1))
        {
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> onFailed = (_, _) => failed.TrySetResult();
            v.MediaFailed += onFailed;
            a.MediaFailed += onFailed;
            _unhookMedia.Add(() => { v.MediaFailed -= onFailed; a.MediaFailed -= onFailed; });
            await Task.Delay(120);
            if (!ct.IsCancellationRequested && _video == v && !failed.Task.IsCompleted)
            {
                clock.Position = position;
                await Task.WhenAny(failed.Task, Task.Delay(150));
            }
            if (ct.IsCancellationRequested || _video != v) { if (_video == v) TearDown(); return false; }
            if (failed.Task.IsCompleted)
            {
                Settings.Log($"{_videoId}: decoder didn't survive the jump to {Fmt.Duration(position)}, opening it again");
                TearDown();
                _retrySame = true;
                return false;
            }
        }
        if (play) clock.Resume();
        _wantPlay = play;
        _lastPos = position;
        SetupSmtc(a);
        AfterOpened();
        return true;
    }

    async Task<bool> OpenMuxedAsync(TimeSpan position, CancellationToken ct)
    {
        var muxed = _manifest?.GetMuxedStreams().OrderByDescending(s => s.VideoQuality.MaxHeight).FirstOrDefault();
        if (muxed == null) return false;
        var ok = await OpenSingleAsync(() => SourceFor(muxed, isVideo: true), position, ct);
        if (ok) _qualities.Clear();
        return ok;
    }

    // ---------- live streams ----------
    // YouTube's live HLS splits video and audio into separate renditions, and the audio is "packed" AAC
    // with an ID3 tag. Windows can't combine those, but plays each one on its own, so live streams run
    // on two players (like regular videos) with drift correction.

    sealed record LiveVariant(int Height, long Bandwidth, string Url, string? AudioGroup);
    List<LiveVariant> _liveVariants = new();
    List<AudioLanguage.HlsAudio> _liveAudio = new();
    LiveVariant? _liveCurrent;
    bool _liveDual;
    DateTime _lastDriftCheck;

    async Task OpenLiveAsync(string hlsUrl, CancellationToken ct)
    {
        try
        {
            var master = await Yt.Http.GetStringAsync(hlsUrl, ct);
            _liveAudio = AudioLanguage.ParseHls(master);
            SetAudioTracks(_liveAudio.GroupBy(a => a.Key).Select(g => g.First()).Select(a => new AudioTrack(a.Key, a.Code,
                AudioLanguage.Label(a.Code, a.Name, a.Kind), AudioLanguage.Rank(a.Code, a.Name, a.Kind, null, Settings.Current.AudioLanguage), null)));
            _liveVariants = System.Text.RegularExpressions.Regex.Matches(master, "#EXT-X-STREAM-INF:([^\\n]*)\\n(https?://\\S+)")
                .Select(m =>
                {
                    var attrs = m.Groups[1].Value;
                    var h = System.Text.RegularExpressions.Regex.Match(attrs, "RESOLUTION=\\d+x(\\d+)");
                    var bw = System.Text.RegularExpressions.Regex.Match(attrs, "BANDWIDTH=(\\d+)");
                    var ag = System.Text.RegularExpressions.Regex.Match(attrs, "AUDIO=\"([^\"]+)\"");
                    return new LiveVariant(h.Success ? int.Parse(h.Groups[1].Value) : 0, bw.Success ? long.Parse(bw.Groups[1].Value) : 0,
                        m.Groups[2].Value, ag.Success ? ag.Groups[1].Value : null);
                })
                .OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("Live master playlist: " + ex.Message); }

        if (_liveVariants.Count > 0 && _liveAudio.Count > 0)
        {
            var pick = _liveVariants.FirstOrDefault(v => v.Height <= Settings.Current.PreferredQuality) ?? _liveVariants[^1];
            if (await OpenLiveDualAsync(pick, ct)) return;
            ct.ThrowIfCancellationRequested();
        }

        // muxed live stream (older format): Windows' HLS player handles it directly
        var result = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(hlsUrl));
        if (result.Status != AdaptiveMediaSourceCreationStatus.Success)
        {
            ShowError("Couldn't open this live stream.");
            return;
        }
        result.MediaSource.DesiredMaxBitrate = uint.MaxValue;
        if (await OpenSingleAsync(() => MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource), TimeSpan.Zero, ct))
        {
            _live = true;
            _qualities.Clear();
            LiveBadge.Visibility = Visibility.Visible;
            SeekArea.Visibility = Visibility.Collapsed;
        }
        else ShowError("Couldn't open this live stream.");
    }

    async Task<bool> OpenLiveDualAsync(LiveVariant variant, CancellationToken ct)
    {
        var inGroup = _liveAudio.Where(a => a.Group == variant.AudioGroup).ToList();
        if (inGroup.Count == 0) inGroup = _liveAudio;
        var audioUrl = (inGroup.FirstOrDefault(a => a.Key == CurrentTrack?.Key) ?? inGroup[0]).Uri;
        var videoAms = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(variant.Url));
        var audioAms = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(audioUrl));
        if (videoAms.Status != AdaptiveMediaSourceCreationStatus.Success || audioAms.Status != AdaptiveMediaSourceCreationStatus.Success)
        {
            Settings.Log($"Live AMS failed: video {videoAms.Status}, audio {audioAms.Status}");
            return false;
        }
        audioAms.MediaSource.DownloadRequested += LiveAudio_DownloadRequested;

        TearDown();
        var v = CreatePlayer(null, isVideo: true);
        var au = CreatePlayer(null, isVideo: false);
        v.IsMuted = true;
        var vOpen = WaitOpenedAsync(v);
        var aOpen = WaitOpenedAsync(au);
        v.Source = MediaSource.CreateFromAdaptiveMediaSource(videoAms.MediaSource);
        au.Source = MediaSource.CreateFromAdaptiveMediaSource(audioAms.MediaSource);
        _video = v; _audio = au; _synced = false; _liveDual = true;
        Element.SetMediaPlayer(v);
        var ok = await Task.WhenAll(vOpen, aOpen);
        if (ct.IsCancellationRequested || _video != v) { if (_video == v) TearDown(); return false; }
        if (!ok[0] || !ok[1]) { Settings.Log($"Live open failed: video {ok[0]}, audio {ok[1]}"); TearDown(); return false; }

        v.Play();
        au.Play();
        _wantPlay = true;
        _live = true;
        _liveCurrent = variant;
        LiveBadge.Visibility = Visibility.Visible;
        SeekArea.Visibility = Visibility.Collapsed;
        HdBadge.Visibility = variant.Height >= 720 ? Visibility.Visible : Visibility.Collapsed;
        SetupSmtc(au);
        AfterOpened();
        Settings.Log($"Playing live {_videoId} {variant.Height}p");
        return true;
    }

    /// <summary>Hands Windows the live audio segments as plain AAC (YouTube wraps them in an ID3 tag).</summary>
    static async void LiveAudio_DownloadRequested(AdaptiveMediaSource sender, AdaptiveMediaSourceDownloadRequestedEventArgs e)
    {
        if (e.ResourceType != AdaptiveMediaSourceResourceType.MediaSegment) return;
        var deferral = e.GetDeferral();
        try
        {
            var b = await Yt.Http.GetByteArrayAsync(e.ResourceUri);
            var off = 0;
            while (b.Length - off > 10 && b[off] == 'I' && b[off + 1] == 'D' && b[off + 2] == '3')
                off += 10 + ((b[off + 6] << 21) | (b[off + 7] << 14) | (b[off + 8] << 7) | b[off + 9]);
            e.Result.Buffer = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(b, off, b.Length - off);
            e.Result.ContentType = "audio/aac";
        }
        catch (Exception ex) { Settings.Log("Live audio segment: " + ex.Message); }
        finally { deferral.Complete(); }
    }

    async Task SwitchLiveQualityAsync(LiveVariant v)
    {
        if (v == _liveCurrent) return;
        SetOpening(true);
        try { if (!await OpenLiveDualAsync(v, _loadCts.Token)) ShowError($"Couldn't switch to {v.Height}p."); }
        catch (OperationCanceledException) { }
        finally { SetOpening(false); }
    }

    async Task<bool> OpenSingleAsync(Func<MediaSource> source, TimeSpan position, CancellationToken ct)
    {
        TearDown();
        var p = CreatePlayer(null, isVideo: true);
        var opened = WaitOpenedAsync(p);
        p.Source = source();
        _video = p; _synced = false;
        Element.SetMediaPlayer(p);
        if (!await opened || ct.IsCancellationRequested) { if (_video == p) TearDown(); return false; }
        Windows.Foundation.TypedEventHandler<MediaPlayer, object> onEnded = (_, _) => DispatcherQueue.TryEnqueue(OnEnded);
        p.MediaEnded += onEnded;
        _unhookMedia.Add(() => p.MediaEnded -= onEnded);
        if (position > TimeSpan.FromSeconds(1)) p.PlaybackSession.Position = position;
        p.PlaybackSession.PlaybackRate = _rate;
        p.Play();
        _wantPlay = true;
        SetupSmtc(p);
        AfterOpened();
        return true;
    }

    /// <summary>Streams a YouTube file through our chunked downloader (see HttpChunkStream).</summary>
    MediaSource SourceFor(IStreamInfo s, bool isVideo)
    {
        var stream = new HttpChunkStream(s.Url, (ulong)s.Size.Bytes);
        _caches.Add(stream.Cache);
        var mime = (isVideo ? "video/" : "audio/") + (s.Container == Container.WebM ? "webm" : "mp4");
        return MediaSource.CreateFromStream(stream, mime);
    }

    MediaPlayer CreatePlayer(MediaTimelineController? clock, bool isVideo)
    {
        // the volume is set before anything plays: no loud start when muted or turned down
        var p = new MediaPlayer { AutoPlay = false, AudioCategory = MediaPlayerAudioCategory.Movie, Volume = VolumeSlider.Value / 100.0, IsMuted = _muted };
#if TESTHOOKS
        TestHooks.Track(p);
#endif
        p.CommandManager.IsEnabled = false; // we drive the Windows media overlay ourselves
        if (clock != null)
        {
            p.TimelineController = clock;
            if (isVideo) p.IsMuted = true;
        }
        Windows.Foundation.TypedEventHandler<MediaPlaybackSession, object> started = (_, _) => { if (isVideo) _vBuf = true; else _aBuf = true; };
        Windows.Foundation.TypedEventHandler<MediaPlaybackSession, object> ended = (_, _) => { if (isVideo) _vBuf = false; else _aBuf = false; };
        Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> onFailed = (_, e) =>
        {
#if TESTHOOKS
            Settings.Log($"fail detail {DateTime.Now:ss.fff}: opened {(DateTime.UtcNow - _openedAt).TotalMilliseconds:0} ms ago, last seek {(DateTime.UtcNow - _lastSeek).TotalMilliseconds:0} ms ago, opening={_opening}, current={ReferenceEquals(p, _video) || ReferenceEquals(p, _audio)}, pos={p.PlaybackSession?.Position.TotalSeconds:0.00}, glow={_ambient?.IsRunning}");
#endif
            Settings.Log($"MediaFailed ({(isVideo ? "video" : "audio")}): {e.Error} {e.ErrorMessage} 0x{e.ExtendedErrorCode?.HResult:X}");
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_opening || (_video != p && _audio != p) || _videoId == null) return;
                // a decoder hiccup mid-video: reconnect at the same spot (a few times) before giving up
                _recoveries.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(2));
                if (_recoveries.Count < 3)
                {
                    _recoveries.Add(DateTime.UtcNow);
                    var at = Position is var now && now > _lastPos ? now : _lastPos;
                    Settings.Log($"Recovering {_videoId} at {at:mm\\:ss} after {e.Error}");
                    var reload = ReloadAsync(at, _wantPlay);
                    return;
                }
                ShowError("Playback stopped: " + (string.IsNullOrEmpty(e.ErrorMessage) ? e.Error.ToString() : e.ErrorMessage));
            });
        };
        var session = p.PlaybackSession;
        session.BufferingStarted += started;
        session.BufferingEnded += ended;
        p.MediaFailed += onFailed;
        _unhookMedia.Add(() => { session.BufferingStarted -= started; session.BufferingEnded -= ended; p.MediaFailed -= onFailed; });
        return p;
    }

    async Task<bool> WaitOpenedAsync(MediaPlayer p)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Windows.Foundation.TypedEventHandler<MediaPlayer, object> onOpened = (_, _) => tcs.TrySetResult(true);
        Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> onFailed = (_, _) => tcs.TrySetResult(false);
        p.MediaOpened += onOpened;
        p.MediaFailed += onFailed;
        _unhookMedia.Add(() => { p.MediaOpened -= onOpened; p.MediaFailed -= onFailed; tcs.TrySetResult(false); });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        return done == tcs.Task && tcs.Task.Result;
    }

    void AfterOpened()
    {
        _ended = false;
        // the stall watchdog starts counting now, not from before this video was loading
        _watchSince = _lastSeek = _openedAt = DateTime.UtcNow;
        _watchPos = Position;
        if (Position > TimeSpan.Zero) _lastPos = Position;
        Poster.Visibility = Visibility.Collapsed;
        ApplyVolume();
        UpdatePlayIcon();
        _tick.Start();
        PokeControls();
        DrawChapterMarks();
    }

    void TearDown()
    {
        _tick.Stop();
        StopAmbient(keepPicture: true);   // before its clock goes away
        try { _clock?.Pause(); } catch { }
        var v = _video; var a = _audio;
        _video = null; _audio = null; _clock = null;
        _vBuf = _aBuf = false; _autoPaused = false; _liveDual = false;
        if (_smtc != null) { _smtc.ButtonPressed -= Smtc_ButtonPressed; _smtc.PlaybackPositionChangeRequested -= Smtc_PositionRequested; _smtc = null; }
        try { Element.SetMediaPlayer(null); } catch { }
        RunAll(_unhookMedia);
        foreach (var p in new[] { v, a })
        {
            if (p == null) continue;
            try { p.TimelineController = null; } catch { }
            try { var source = p.Source as IDisposable; p.Source = null; source?.Dispose(); } catch { }
            try { p.Dispose(); } catch { }
        }
        foreach (var c in _caches) c.Dispose();
        _caches.Clear();
    }

    void OnEnded()
    {
        if (Loop && !_live) { _ended = false; SeekTo(TimeSpan.Zero); Play(); return; }
        _ended = true;
        _wantPlay = false;
        _clock?.Pause();
        UpdatePlayIcon();
        ShowControls(true);
        MediaEnded?.Invoke(this, EventArgs.Empty);
    }

    async Task SwitchQualityAsync(Quality q)
    {
        if (q == _current || _manifest == null || _opening) return;
        _pickedHeight = q.Height;
        var pos = Position;
        var play = _wantPlay;
        var ct = _loadCts.Token;
        SetOpening(true);
        try
        {
            if (!await OpenQualityAsync(q, pos, play, ct)) ShowError($"Couldn't play {q.Label}.");
        }
        catch (OperationCanceledException) { }
        finally { if (!ct.IsCancellationRequested) SetOpening(false); }
    }

    /// <summary>The video track ran to its end while the clock is near the start: that codec doesn't work here.</summary>
    async Task RecoverFromBadVideoAsync()
    {
        if (_recovering || _currentVideoStream == null || _current == null) return;
        _recovering = true;
        var ct = _loadCts.Token;
        try
        {
            Settings.Log($"Video track ended early ({_currentVideoStream.VideoCodec}); trying another codec");
            _badStreams.Add(_currentVideoStream.Url);
            var pos = _lastPos;
            SetOpening(true);
            if (!await OpenQualityAsync(_current, pos, _wantPlay, ct) && !ct.IsCancellationRequested && !await OpenMuxedAsync(pos, ct) && !ct.IsCancellationRequested)
                ShowError("This video can't be played on this PC. Installing \"VP9 Video Extensions\" from the Microsoft Store may help.");
        }
        catch (OperationCanceledException) { }
        finally { if (!ct.IsCancellationRequested) SetOpening(false); _recovering = false; }
    }

    // ================= captions =================

    async Task LoadCaptionsAsync(string videoId, CancellationToken ct)
    {
        _ccManifest = null;
        _ccTrack = null;
        _ccLabel = "Off";
        UpdateCaptionUi();
        try
        {
            ClosedCaptionManifest found;
            try { found = await Yt.Client.Videos.ClosedCaptions.GetManifestAsync(videoId, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Settings.Log("Captions, first try: " + ex.Message.Split('\n')[0]);
                await Task.Delay(1500, ct);
                found = await Yt.Client.Videos.ClosedCaptions.GetManifestAsync(videoId, ct);
            }
            ct.ThrowIfCancellationRequested();
            _ccManifest = found;
            UpdateCaptionUi();
            if (Settings.Current.CaptionsEnabled && PickDefaultTrack() is { } t)
                await SetCaptionTrackAsync(t, Label(t), remember: false);
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) Settings.Log("Captions: " + ex.Message); }
    }

    static string Label(ClosedCaptionTrackInfo t) =>
        t.IsAutoGenerated && !t.Language.Name.Contains("auto-generated", StringComparison.OrdinalIgnoreCase) ? $"{t.Language.Name} (auto-generated)" : t.Language.Name;

    ClosedCaptionTrackInfo? PickDefaultTrack()
    {
        var tracks = _ccManifest?.Tracks;
        if (tracks == null || tracks.Count == 0) return null;
        var lang = Settings.Current.CaptionLanguage;
        bool Is(ClosedCaptionTrackInfo t, string code) => t.Language.Code.Equals(code, StringComparison.OrdinalIgnoreCase)
                                                          || t.Language.Code.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase);
        return tracks.FirstOrDefault(t => Is(t, lang) && !t.IsAutoGenerated)
               ?? tracks.FirstOrDefault(t => Is(t, lang))
               ?? tracks.FirstOrDefault(t => Is(t, "en") && !t.IsAutoGenerated)
               ?? tracks.FirstOrDefault(t => !t.IsAutoGenerated)
               ?? tracks[0];
    }

    async Task SetCaptionTrackAsync(ClosedCaptionTrackInfo? info, string? label, bool remember = true)
    {
        if (info == null)
        {
            _ccTrack = null;
            _ccLabel = "Off";
            if (remember) { Settings.Current.CaptionsEnabled = false; Settings.Save(); }
            UpdateCaptionUi();
            return;
        }
        var ct = _loadCts.Token;
        try
        {
            var track = await Yt.Client.Videos.ClosedCaptions.GetAsync(info, ct);
            if (ct.IsCancellationRequested) return;   // another video was opened meanwhile
            _ccTrack = track;
            _ccRolling = info.IsAutoGenerated;
            _ccLabel = label ?? Label(info);
            if (remember)
            {
                Settings.Current.CaptionsEnabled = true;
                Settings.Current.CaptionLanguage = info.Language.Code.Split('-')[0];
                Settings.Save();
            }
            UpdateCaptionUi();
            if (remember) Flash("", _ccLabel);
        }
        catch (YoutubeExplode.Exceptions.RequestLimitExceededException)
        {
            Settings.Log("Caption track refused: YouTube's rate limit");
            if (!ct.IsCancellationRequested && remember) CaptionNotice("YouTube is limiting translated captions right now. Try again later.");
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            Settings.Log("Caption track failed: " + ex.Message);
            Flash("", "Captions unavailable");
        }
    }

    /// <summary>A short message where the captions are, for things that don't fit the small badge.</summary>
    async void CaptionNotice(string text)
    {
        CaptionText.Text = text;
        CaptionBox.Visibility = Visibility.Visible;
        _noticeUntil = DateTime.UtcNow.AddSeconds(4);
        await Task.Delay(4100);
        if (_disposed || DateTime.UtcNow < _noticeUntil) return;
        _lastCaption = null;
        if (_ccTrack == null) CaptionBox.Visibility = Visibility.Collapsed;
    }

    DateTime _noticeUntil;

    void UpdateCaptionUi()
    {
        var has = _ccManifest?.Tracks.Count > 0;
        CaptionsButton.Opacity = has ? 1 : 0.4;
        CaptionsUnderline.Visibility = _ccTrack != null ? Visibility.Visible : Visibility.Collapsed;
        if (_ccTrack == null) { CaptionBox.Visibility = Visibility.Collapsed; _lastCaption = null; }
    }

    bool _ccRolling;

    void UpdateCaption(TimeSpan pos)
    {
        if (_ccTrack == null || DateTime.UtcNow < _noticeUntil) return;
        var cap = _ccTrack.TryGetByTime(pos);
        var text = cap?.Text?.Trim();
        // Rolling lines: the previous caption lines stay above the current one (YouTube does this for
        // auto-generated captions). "Lines shown" in the gear menu picks how many stay on screen.
        var lines = Math.Clamp(Settings.Current.CaptionLines, 1, 3);
        if (cap != null && lines > 1)
        {
            var list = _ccTrack.Captions;
            var i = IndexOf(list, cap);
            var shown = new List<string> { text ?? "" };
            for (var j = i - 1; j >= 0 && shown.Count < lines; j--)
            {
                var prev = list[j];
                var next = list[j + 1];
                var gap = next.Offset - (prev.Offset + prev.Duration);
                var prevText = prev.Text?.Trim();
                if (string.IsNullOrEmpty(prevText) || gap > TimeSpan.FromSeconds(2)) break;
                if (shown.Contains(prevText)) continue;
                shown.Insert(0, prevText);
            }
            text = string.Join("\n", shown);
        }
        if (text == _lastCaption) return;
        _lastCaption = text;
        CaptionText.Text = text ?? "";
        CaptionBox.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Raised when caption size or lines change (gear menu, keys or the Settings page), so every open player updates.</summary>
    public static event EventHandler? CaptionStyleChanged;
    public static void NotifyCaptionStyleChanged() => CaptionStyleChanged?.Invoke(null, EventArgs.Empty);

    void OnCaptionStyleChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { ApplyCaptionSize(); _lastCaption = null; });

    static readonly (string Label, double Scale)[] CaptionSizes = [("Small", 0.75), ("Normal", 1.0), ("Large", 1.25), ("Extra large", 1.5)];

    /// <summary>Caption text size: about YouTube's default at Normal, scaled by the size setting.</summary>
    void ApplyCaptionSize()
    {
        var scale = Math.Clamp(Settings.Current.CaptionScale, 0.5, 2.0);
        CaptionText.FontSize = Math.Clamp(Root.ActualHeight * 0.03, 12, 32) * scale;
        CaptionText.LineHeight = CaptionText.FontSize * 1.3;
        CaptionBox.MaxWidth = Math.Max(200, Root.ActualWidth * 0.8);
    }

    public void ChangeCaptionSize(int direction)
    {
        var i = Array.FindIndex(CaptionSizes, s => Math.Abs(s.Scale - Settings.Current.CaptionScale) < 0.01);
        if (i < 0) i = 1;
        i = Math.Clamp(i + direction, 0, CaptionSizes.Length - 1);
        SetCaptionScale(CaptionSizes[i].Scale);
        Flash("", $"Captions: {CaptionSizes[i].Label}");
    }

    void SetCaptionScale(double scale)
    {
        Settings.Current.CaptionScale = scale;
        Settings.Save();
        NotifyCaptionStyleChanged();
    }

    void SetCaptionLines(int lines)
    {
        Settings.Current.CaptionLines = lines;
        Settings.Save();
        NotifyCaptionStyleChanged();
    }

    static int IndexOf(IReadOnlyList<ClosedCaption> list, ClosedCaption cap)
    {
        for (var i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], cap)) return i;
        return -1;
    }

    // Languages offered for YouTube's machine translation of captions.
    static readonly (string Code, string Name)[] TranslateTo =
    [
        ("en", "English"), ("hi", "Hindi"), ("ur", "Urdu"), ("ar", "Arabic"), ("es", "Spanish"), ("fr", "French"),
        ("de", "German"), ("pt", "Portuguese"), ("ru", "Russian"), ("ja", "Japanese"), ("ko", "Korean"),
        ("zh-Hans", "Chinese (Simplified)"), ("id", "Indonesian"), ("tr", "Turkish"), ("it", "Italian"), ("bn", "Bengali"),
    ];

    // ================= clock / UI loop =================

    void Tick()
    {
        if (_video == null) return;
        AmbientTick();

        if (_synced && _clock != null && !_ended)
        {
            // Keep audio and video together: hold the shared clock while either stream is buffering.
            var buffering = _vBuf || _aBuf;
            if (buffering && _wantPlay && !_autoPaused && _clock.State == MediaTimelineControllerState.Running)
            {
                _clock.Pause();
                _autoPaused = true;
                _stallStart = DateTime.UtcNow;
            }
            else if (_autoPaused && (!buffering || DateTime.UtcNow - _stallStart > TimeSpan.FromSeconds(6)))
            {
                _autoPaused = false;
                _vBuf = _aBuf = false;
                if (_wantPlay) _clock.Resume();
            }
        }

        // (not right after a seek or a loop back to the start: the picture needs a moment to follow the clock)
        if (_synced && _clock != null && !_opening && !_recovering && DateTime.UtcNow - _lastSeek > TimeSpan.FromSeconds(4))
        {
            var vpos = _video.PlaybackSession.Position;
            var vdur = _video.PlaybackSession.NaturalDuration;
            if (vdur > TimeSpan.FromSeconds(10) && vpos >= vdur - TimeSpan.FromSeconds(1) && _clock.Position < vdur - TimeSpan.FromSeconds(5))
            {
                _ = RecoverFromBadVideoAsync();
                return;
            }
        }

        if (_liveDual && _audio != null && DateTime.UtcNow - _lastDriftCheck > TimeSpan.FromSeconds(2))
        {
            // keep the separate live audio in step with the video
            _lastDriftCheck = DateTime.UtcNow;
            var vp = _video.PlaybackSession.Position;
            var drift = _audio.PlaybackSession.Position - vp;
            if (Math.Abs(drift.TotalSeconds) > 0.35 && _video.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                _audio.PlaybackSession.Position = vp;
        }

        var state = _video.PlaybackSession.PlaybackState;
        Spinner.IsActive = _opening || (_synced ? _vBuf || _aBuf : state is MediaPlaybackState.Buffering or MediaPlaybackState.Opening);
        if (!_synced && !_ended) _wantPlay = state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;

        var pos = Position;
        var dur = Duration;
        if (pos > TimeSpan.Zero && state is MediaPlaybackState.Playing or MediaPlaybackState.Paused && !_opening) _lastPos = pos;

        // stall watchdog: playing, but the picture hasn't moved for 20 s → reconnect at the same spot
        if (_wantPlay && !_ended && !_opening && !_recovering && !_live && _videoId != null)
        {
            if (Math.Abs((pos - _watchPos).TotalSeconds) > 0.2) { _watchPos = pos; _watchSince = DateTime.UtcNow; }
            else if (DateTime.UtcNow - _watchSince > TimeSpan.FromSeconds(20))
            {
                _watchSince = DateTime.UtcNow;
                Settings.Log($"Playback of {_videoId} stalled at {pos:mm\\:ss}; reconnecting");
                _ = ReloadAsync(pos, play: true);
                return;
            }
        }
        else _watchSince = DateTime.UtcNow;

        UpdateCaption(pos);
        if (!_live && _pendingSeek < 0 && DateTime.UtcNow - _lastSeek > TimeSpan.FromMilliseconds(400))
        {
            _updatingSlider = true;
            if (Math.Abs(SeekBar.Maximum - Math.Max(1, dur.TotalSeconds)) > 0.5)
            {
                SeekBar.Maximum = Math.Max(1, dur.TotalSeconds);
                DrawChapterMarks();
            }
            SeekBar.Value = Math.Min(pos.TotalSeconds, SeekBar.Maximum);
            _updatingSlider = false;
        }
        TimeText.Text = _live ? "Live" : $"{Fmt.Duration(pos)} / {Fmt.Duration(dur)}";
        UpdateChapterText(pos);
        UpdatePlayIcon();

        if (_smtc != null && !_live && DateTime.UtcNow - _lastSmtcTimeline > TimeSpan.FromSeconds(5) && dur > TimeSpan.Zero)
        {
            _lastSmtcTimeline = DateTime.UtcNow;
            _smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero, MinSeekTime = TimeSpan.Zero, Position = pos, MaxSeekTime = dur, EndTime = dur,
            });
        }
    }

    void SetOpening(bool on)
    {
        _opening = on;
        Spinner.IsActive = on;
    }

    void ShowError(string? message)
    {
        ErrorPanel.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = message ?? "";
        if (message != null) { Spinner.IsActive = false; ShowControls(true); StopAmbient(keepPicture: false); }
    }

    string? _lastPlayGlyph;
    void UpdatePlayIcon()
    {
        var glyph = _ended ? "" : _wantPlay ? "" : "";
        if (glyph == _lastPlayGlyph) return;
        _lastPlayGlyph = glyph;
        PlayIcon.Glyph = glyph;
        ToolTipService.SetToolTip(PlayButton, _ended ? "Replay" : _wantPlay ? "Pause (k)" : "Play (k)");
        if (_smtc != null) _smtc.PlaybackStatus = _wantPlay ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
    }

    void ApplyVolume()
    {
        var vol = VolumeSlider.Value / 100.0;
        var target = _synced || _liveDual ? _audio : _video;
        if (target != null)
        {
            target.Volume = vol;
            target.IsMuted = _muted;
        }
        VolumeIcon.Glyph = _muted || vol == 0 ? "" : vol < 0.34 ? "" : vol < 0.67 ? "" : "";
    }

    void SetRate(double r)
    {
        _rate = r;
        if (_synced && _clock != null) _clock.ClockRate = r;
        else if (_video != null) _video.PlaybackSession.PlaybackRate = r;
    }

    void Flash(string glyph, string? text)
    {
        FlashIcon.Glyph = glyph;
        FlashText.Text = text ?? "";
        FlashText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        FlashBadge.Width = FlashBadge.Height = string.IsNullOrEmpty(text) ? 72 : 96;
        FlashBadge.CornerRadius = new CornerRadius(FlashBadge.Width / 2);
        FlashBadge.Opacity = 1;
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    // ================= chapters =================

    void DrawChapterMarks()
    {
        ChapterMarks.Children.Clear();
        var dur = Duration.TotalSeconds;
        var w = SeekArea.ActualWidth;
        if (_chapters.Count < 2 || dur <= 0 || w <= 0) return;
        const double inset = 10; // the slider thumb's radius: the track starts/ends this far in
        foreach (var (start, _) in _chapters.Skip(1))
        {
            var x = inset + start.TotalSeconds / dur * (w - 2 * inset);
            var gap = new Rectangle { Width = 3, Height = 6, Fill = new SolidColorBrush(Microsoft.UI.Colors.Black) };
            Canvas.SetLeft(gap, x - 1.5);
            ChapterMarks.Children.Add(gap);
        }
    }

    void UpdateChapterText(TimeSpan pos)
    {
        if (_chapters.Count < 2 || _shorts) { ChapterText.Visibility = Visibility.Collapsed; return; }
        var current = _chapters.LastOrDefault(c => c.Start <= pos);
        ChapterText.Text = "•  " + current.Title;
        ChapterText.Visibility = Visibility.Visible;
    }

    void SeekArea_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChapterMarks();

    // ================= seek bar hover preview =================

    bool _shorts;
    Task<Storyboard?>? _storyboard;
    string? _storyboardFor;
    readonly Dictionary<Uri, BitmapImage> _sheets = new();

    async Task<Storyboard?> LoadStoryboardAsync(string id)
    {
        try { return await InnerTube.StoryboardAsync(id, _loadCts.Token); }
        catch (Exception ex) { Settings.Log("Storyboard: " + ex.Message); return null; }
    }

    void SeekArea_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var dur = Duration;
        if (_video == null || _live || dur <= TimeSpan.Zero || _videoId == null) return;
        const double inset = 10;
        var w = SeekArea.ActualWidth;
        var x = e.GetCurrentPoint(SeekArea).Position.X;
        var t = TimeSpan.FromSeconds(Math.Clamp((x - inset) / Math.Max(1, w - 2 * inset), 0, 1) * dur.TotalSeconds);

        if (_storyboardFor != _videoId) { _storyboardFor = _videoId; _sheets.Clear(); _storyboard = LoadStoryboardAsync(_videoId); }
        var sb = _storyboard is { IsCompletedSuccessfully: true } task ? task.Result : null;

        double boxW = 72, frameH = 0;
        if (sb != null)
        {
            var scale = Math.Clamp(176.0 / sb.Width, 0.6, 2.0);
            double fw = sb.Width * scale, fh = sb.Height * scale;
            var (uri, col, row) = sb.FrameAt(t, dur);
            if (!_sheets.TryGetValue(uri, out var bmp)) { bmp = new BitmapImage(uri); _sheets[uri] = bmp; }
            PreviewImage.Source = bmp;
            PreviewImage.Width = sb.Columns * fw;
            PreviewImage.Height = sb.Rows * fh;
            Canvas.SetLeft(PreviewImage, -col * fw);
            Canvas.SetTop(PreviewImage, -row * fh);
            PreviewClip.Width = fw;
            PreviewClip.Height = fh;
            PreviewClip.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, fw, fh) };
            PreviewFrame.Visibility = Visibility.Visible;
            boxW = fw + 4;
            frameH = fh + 4;
        }
        else PreviewFrame.Visibility = Visibility.Collapsed;

        var chapter = _chapters.Count > 1 ? _chapters.LastOrDefault(c => c.Start <= t).Title : null;
        PreviewChapter.Text = chapter ?? "";
        PreviewChapter.Visibility = chapter != null ? Visibility.Visible : Visibility.Collapsed;
        PreviewChapter.MaxWidth = Math.Max(boxW, 160);
        PreviewTime.Text = Fmt.Duration(t);
        PreviewBox.Width = Math.Max(boxW, chapter != null ? 160 : 72);
        PreviewBox.Visibility = Visibility.Visible;
        var boxH = frameH + 26 + (chapter != null ? 18 : 0);
        Canvas.SetLeft(PreviewBox, Math.Clamp(x - PreviewBox.Width / 2, 0, Math.Max(0, w - PreviewBox.Width)));
        Canvas.SetTop(PreviewBox, -boxH - 6);
    }

    void SeekArea_PointerExited(object sender, PointerRoutedEventArgs e) => PreviewBox.Visibility = Visibility.Collapsed;

    /// <summary>Rounds the player's corners (0 = square, for full screen, miniplayer and theater).</summary>
    public void SetCorners(double radius)
    {
        Corners.Visibility = radius > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var corner in new[] { CornerTL, CornerTR, CornerBL, CornerBR, GlowTL, GlowTR, GlowBL, GlowBR }) corner.Width = corner.Height = radius;
        if (radius <= 0) GlowCorners.Visibility = Visibility.Collapsed;
    }

    // ================= ambient light =================

    AmbientGlow? _ambient;
    Func<bool>? _ambientVisible;
    readonly List<ChunkCache> _ambientCaches = new();
    static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();

    /// <summary>Gives the player a glow to drive, and a way to know whether anyone can see it.</summary>
    public void UseAmbient(AmbientGlow glow, Func<bool> visible)
    {
        _ambient = glow;
        _ambientVisible = visible;
        glow.CornersChanged = ShowGlowCorners;
    }

    /// <summary>Starts or stops the glow as needed: only while it's wanted and can actually be seen.</summary>
    void AmbientTick()
    {
        if (_ambient is not { } glow) return;
        var want = Settings.Current.Ambient > 0 && !glow.Failed && _video != null && !_opening && _ambientVisible?.Invoke() == true && UiSettings.AnimationsEnabled;
        // the main video opens and settles first: two decoders starting at once is asking for trouble
        if (want && !glow.IsRunning) { if (DateTime.UtcNow - _openedAt > TimeSpan.FromSeconds(1.5) && !_vBuf && !_aBuf) StartAmbient(glow); }
        else if (!want && glow.IsRunning) StopAmbient(keepPicture: false);
        else if (glow.IsRunning) glow.Follow(Position, _wantPlay && !_autoPaused, _rate);
    }

    void StartAmbient(AmbientGlow glow)
    {
        if (_liveDual && _liveVariants.Count > 0) { _ = StartLiveAmbientAsync(glow, _liveVariants[^1].Url); return; }
        // the smallest picture there is; VP9 first, like the main video
        IStreamInfo? small = _manifest?.GetVideoOnlyStreams().Where(s => CodecRank(s) == 0).MinBy(s => s.VideoQuality.MaxHeight)
                             ?? (IStreamInfo?)_manifest?.GetVideoOnlyStreams().MinBy(s => s.VideoQuality.MaxHeight)
                             ?? _manifest?.GetMuxedStreams().MinBy(s => s.VideoQuality.MaxHeight);
        if (small == null) { glow.Failed = true; return; }
        glow.Start(() =>
        {
            foreach (var c in _ambientCaches) c.Dispose();
            _ambientCaches.Clear();
            var stream = new HttpChunkStream(small.Url, (ulong)small.Size.Bytes);
            _ambientCaches.Add(stream.Cache);
            return MediaSource.CreateFromStream(stream, "video/" + (small.Container == Container.WebM ? "webm" : "mp4"));
        }, live: false);
    }

    async Task StartLiveAmbientAsync(AmbientGlow glow, string url)
    {
        if (_ambientOpening) return;
        _ambientOpening = true;
        var ct = _loadCts.Token;
        try
        {
            var ams = await AdaptiveMediaSource.CreateFromUriAsync(new Uri(url));
            if (ct.IsCancellationRequested || _video == null || !_liveDual) return;
            if (ams.Status != AdaptiveMediaSourceCreationStatus.Success) { glow.Failed = true; return; }
            glow.Start(() => MediaSource.CreateFromAdaptiveMediaSource(ams.MediaSource), live: true);
        }
        catch (Exception ex) { Settings.Log("Ambient light, live: " + ex.Message); glow.Failed = true; }
        finally { _ambientOpening = false; }
    }

    bool _ambientOpening;
    DateTime _openedAt;

    void StopAmbient(bool keepPicture)
    {
        _ambient?.Stop(keepPicture);
        foreach (var c in _ambientCaches) c.Dispose();
        _ambientCaches.Clear();
    }

    readonly SolidColorBrush[] _glowBrushes = [new(), new(), new(), new()];

    void ShowGlowCorners(Windows.UI.Color[]? colors)
    {
        if (colors == null || Corners.Visibility == Visibility.Collapsed) { GlowCorners.Visibility = Visibility.Collapsed; return; }
        // the glow as it looks over the window's background
        var under = ActualTheme == ElementTheme.Light ? 243 : 32;
        for (var i = 0; i < 4; i++)
        {
            var c = colors[i];
            byte Over(byte v) => (byte)Math.Min(255, v + under * (255 - c.A) / 255);
            _glowBrushes[i].Color = Windows.UI.Color.FromArgb(255, Over(c.R), Over(c.G), Over(c.B));
        }
        if (GlowCorners.Visibility == Visibility.Visible) return;
        (GlowTL.Fill, GlowTR.Fill, GlowBL.Fill, GlowBR.Fill) = (_glowBrushes[0], _glowBrushes[1], _glowBrushes[2], _glowBrushes[3]);
        GlowCorners.Visibility = Visibility.Visible;
    }

    /// <summary>Vertical Shorts layout: loops, and hides buttons that don't apply.</summary>
    public bool ShortsMode
    {
        set
        {
            Loop = value;
            _shorts = value;
            var v = value ? Visibility.Collapsed : Visibility.Visible;
            TheaterButton.Visibility = MiniButton.Visibility = ChapterText.Visibility = v;
            if (value) NextButton.Visibility = Visibility.Collapsed;
        }
    }

    // ================= Windows media overlay (media keys) =================

    void SetupSmtc(MediaPlayer p)
    {
        _smtc = p.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = _smtc.IsPauseEnabled = true;
        _smtc.IsNextEnabled = _hasNext;
        _smtc.IsPreviousEnabled = _hasPrevious;
        _smtc.ButtonPressed += Smtc_ButtonPressed;
        _smtc.PlaybackPositionChangeRequested += Smtc_PositionRequested;
        UpdateSmtcDisplay();
    }

    void UpdateSmtcDisplay()
    {
        if (_smtc == null) return;
        var d = _smtc.DisplayUpdater;
        d.Type = MediaPlaybackType.Video;
        d.VideoProperties.Title = _title;
        d.VideoProperties.Subtitle = _channel;
        if (_thumb != null) d.Thumbnail = RandomAccessStreamReference.CreateFromUri(_thumb);
        d.Update();
        _smtc.PlaybackStatus = _wantPlay ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
    }

    void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play: Play(); break;
                case SystemMediaTransportControlsButton.Pause: Pause(); break;
                case SystemMediaTransportControlsButton.Next: NextRequested?.Invoke(this, EventArgs.Empty); break;
                case SystemMediaTransportControlsButton.Previous: PreviousRequested?.Invoke(this, EventArgs.Empty); break;
            }
        });
    }

    void Smtc_PositionRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args) =>
        DispatcherQueue.TryEnqueue(() => SeekTo(args.RequestedPlaybackPosition));

    // ================= controls =================

    void ShowControls(bool show)
    {
        ControlsPanel.Opacity = show ? 1 : 0;
        ControlsPanel.IsHitTestVisible = show;
        CaptionBox.Margin = new Thickness(24, 0, 24, show ? 96 : 24);
    }

    void PokeControls()
    {
        ShowControls(true);
        _hide.Stop();
        _hide.Start();
    }

    void Root_PointerMoved(object sender, PointerRoutedEventArgs e) => PokeControls();
    void Root_PointerExited(object sender, PointerRoutedEventArgs e) { if (_wantPlay) ShowControls(false); }

    void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var h = e.NewSize.Height;
        // about YouTube's default caption size, and wide enough lines that sentences don't get chopped up
        ApplyCaptionSize();
        var compact = e.NewSize.Width < 560;
        VolumeSlider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ChapterText.MaxWidth = compact ? 0 : 260;
        TheaterButton.Visibility = compact || _shorts ? Visibility.Collapsed : Visibility.Visible;
    }

    void HitArea_Tapped(object sender, TappedRoutedEventArgs e)
    {
        TogglePlay();
        Flash(_wantPlay ? "" : "", null);
    }

    void HitArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        TogglePlay(); // undo the single tap that preceded the double tap
        FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();
    void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke(this, EventArgs.Empty);
    void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();
    void Captions_Click(object sender, RoutedEventArgs e) => ToggleCaptions();
    void Fullscreen_Click(object sender, RoutedEventArgs e) => FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);
    void Theater_Click(object sender, RoutedEventArgs e) => TheaterToggleRequested?.Invoke(this, EventArgs.Empty);
    void Mini_Click(object sender, RoutedEventArgs e) => MiniToggleRequested?.Invoke(this, EventArgs.Empty);

    void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_videoId == null) return;
        _ = ReloadAsync(_lastPos, play: true);
    }

    void SeekBar_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _video == null) return;
        _pendingSeek = e.NewValue;
        TimeText.Text = $"{Fmt.Duration(TimeSpan.FromSeconds(e.NewValue))} / {Fmt.Duration(Duration)}";
        _seekDebounce.Stop();
        _seekDebounce.Start();
    }

    void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider) return;
        if (e.NewValue > 0) _muted = false;
        ApplyVolume();
        Settings.Current.Volume = e.NewValue / 100.0;
    }

    /// <summary>The gear menu: autoplay, loop, captions, speed, quality — like YouTube's.</summary>
    void Settings_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();

        var autoplay = new ToggleMenuFlyoutItem { Text = "Autoplay", IsChecked = Settings.Current.Autoplay, Icon = new FontIcon { Glyph = "" } };
        autoplay.Click += (_, _) => { Settings.Current.Autoplay = autoplay.IsChecked; Settings.Save(); AutoplayChanged?.Invoke(this, EventArgs.Empty); };
        menu.Items.Add(autoplay);

        var loop = new ToggleMenuFlyoutItem { Text = "Loop", IsChecked = Loop, Icon = new FontIcon { Glyph = "" } };
        loop.Click += (_, _) => Loop = loop.IsChecked;
        menu.Items.Add(loop);
        menu.Items.Add(new MenuFlyoutSeparator());

        // Subtitles / CC
        var cc = new MenuFlyoutSubItem { Text = $"Subtitles/CC  ·  {_ccLabel}", Icon = new FontIcon { Glyph = "" } };
        var off = new RadioMenuFlyoutItem { Text = "Off", GroupName = "cc", IsChecked = _ccTrack == null };
        off.Click += async (_, _) => await SetCaptionTrackAsync(null, null);
        cc.Items.Add(off);
        var tracks = _ccManifest?.Tracks ?? [];
        foreach (var t in tracks.OrderBy(t => t.IsAutoGenerated).ThenBy(t => t.Language.Name))
        {
            var label = Label(t);
            var item = new RadioMenuFlyoutItem { Text = label, GroupName = "cc", IsChecked = _ccLabel == label };
            item.Click += async (_, _) => await SetCaptionTrackAsync(t, label);
            cc.Items.Add(item);
        }
        if (tracks.Count > 0)
        {
            var source = tracks.FirstOrDefault(t => !t.IsAutoGenerated) ?? tracks[0];
            var translate = new MenuFlyoutSubItem { Text = "Auto-translate" };
            foreach (var (code, name) in TranslateTo)
            {
                var label = $"{name} (auto-translated)";
                var item = new RadioMenuFlyoutItem { Text = name, GroupName = "cc", IsChecked = _ccLabel == label };
                item.Click += async (_, _) =>
                {
                    var info = new ClosedCaptionTrackInfo(source.Url + "&tlang=" + code, new YoutubeExplode.Videos.ClosedCaptions.Language(code, name), true);
                    await SetCaptionTrackAsync(info, label);
                };
                translate.Items.Add(item);
            }
            cc.Items.Add(new MenuFlyoutSeparator());
            cc.Items.Add(translate);
        }
        else cc.Items.Add(new MenuFlyoutItem { Text = "No captions for this video", IsEnabled = false });

        // caption look: size and how many lines stay on screen
        cc.Items.Add(new MenuFlyoutSeparator());
        var sizeNow = CaptionSizes.FirstOrDefault(s => Math.Abs(s.Scale - Settings.Current.CaptionScale) < 0.01).Label ?? "Normal";
        var size = new MenuFlyoutSubItem { Text = $"Caption size  ·  {sizeNow}" };
        foreach (var (label, scale) in CaptionSizes)
        {
            var item = new RadioMenuFlyoutItem { Text = label, GroupName = "ccsize", IsChecked = label == sizeNow };
            item.Click += (_, _) => SetCaptionScale(scale);
            size.Items.Add(item);
        }
        cc.Items.Add(size);
        var linesNow = Math.Clamp(Settings.Current.CaptionLines, 1, 3);
        var lines = new MenuFlyoutSubItem { Text = $"Lines shown  ·  {linesNow}" };
        foreach (var n in new[] { 1, 2, 3 })
        {
            var item = new RadioMenuFlyoutItem { Text = n == 1 ? "1 line" : $"{n} lines", GroupName = "cclines", IsChecked = n == linesNow };
            item.Click += (_, _) => SetCaptionLines(n);
            lines.Items.Add(item);
        }
        cc.Items.Add(lines);
        menu.Items.Add(cc);

        // Playback speed
        var speed = new MenuFlyoutSubItem { Text = $"Playback speed  ·  {(_rate == 1 ? "Normal" : _rate + "x")}", Icon = new FontIcon { Glyph = "" } };
        foreach (var r in Speeds)
        {
            var item = new RadioMenuFlyoutItem { Text = r == 1.0 ? "Normal" : $"{r}", GroupName = "speed", IsChecked = r == _rate };
            item.Click += (_, _) => SetRate(r);
            speed.Items.Add(item);
        }
        menu.Items.Add(speed);

        // Ambient light
        if (_ambient != null)
        {
            string[] levels = ["Off", "Soft", "Normal", "Strong"];
            var now = Math.Clamp(Settings.Current.Ambient, 0, 3);
            var ambient = new MenuFlyoutSubItem { Text = $"Ambient light  ·  {levels[now]}", Icon = new FontIcon { Glyph = "" } };
            for (var i = 0; i < levels.Length; i++)
            {
                var level = i;
                var item = new RadioMenuFlyoutItem { Text = levels[i], GroupName = "ambient", IsChecked = i == now };
                item.Click += (_, _) => { Settings.Current.Ambient = level; Settings.Save(); };
                ambient.Items.Add(item);
            }
            menu.Items.Add(ambient);
        }

        // Audio language (dubbed videos; also the globe button)
        if (_audioTracks.Count > 1)
        {
            var audio = new MenuFlyoutSubItem { Text = $"Audio language  ·  {CurrentTrack?.Label}", Icon = new FontIcon { Glyph = "" } };
            FillAudioMenu(audio.Items);
            menu.Items.Add(audio);
        }

        // Quality
        var quality = new MenuFlyoutSubItem { Text = $"Quality  ·  {_current?.Label ?? (_live ? "Auto" : "—")}", Icon = new FontIcon { Glyph = "" } };
        if (_liveDual)
        {
            quality.Text = $"Quality  ·  {_liveCurrent?.Height}p";
            foreach (var lv in _liveVariants.GroupBy(v => v.Height).Select(g => g.OrderByDescending(v => v.Bandwidth).First()))
            {
                var item = new RadioMenuFlyoutItem { Text = $"{lv.Height}p", GroupName = "quality", IsChecked = lv.Height == _liveCurrent?.Height };
                item.Click += async (_, _) => await SwitchLiveQualityAsync(lv);
                quality.Items.Add(item);
            }
        }
        else if (_qualities.Count == 0) quality.Items.Add(new MenuFlyoutItem { Text = _live ? "Auto (live)" : "Only one quality available", IsEnabled = false });
        foreach (var q in _qualities)
        {
            var codec = q.Candidates[0].VideoCodec.Split('.')[0];
            var badge = q.Height >= 2160 ? "  4K" : q.Height >= 720 ? "  HD" : "";
            var item = new RadioMenuFlyoutItem { Text = $"{q.Label}{badge}", GroupName = "quality", IsChecked = q == _current };
            ToolTipService.SetToolTip(item, codec);
            item.Click += async (_, _) => await SwitchQualityAsync(q);
            quality.Items.Add(item);
        }
        menu.Items.Add(quality);

        menu.ShowAt(SettingsButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
        _hide.Stop();
    }

#if TESTHOOKS
    public object TestState() => new
    {
        id = _videoId, opening = _opening, playing = _wantPlay, pos = Position.TotalSeconds, dur = Duration.TotalSeconds, live = _live, synced = _synced,
        quality = _current?.Label, liveQuality = _liveCurrent?.Height, codec = _currentVideoStream?.VideoCodec, audio = CurrentTrack?.Label, tracks = _audioTracks.Count,
        audioButton = AudioButton.Visibility == Visibility.Visible ? AudioText.Text : null, error = ErrorPanel.Visibility == Visibility.Visible ? ErrorText.Text : null,
        liveBadge = LiveBadge.Visibility == Visibility.Visible, seekBar = SeekArea.Visibility == Visibility.Visible, time = TimeText.Text, pending = _pending != null,
        muted = _muted, volume = VolumeSlider.Value, rate = _rate, loop = Loop, ended = _ended, upNext = UpNextPanel.Visibility == Visibility.Visible,
        cc = _ccLabel, ccTracks = _ccManifest?.Tracks.Count, caption = CaptionBox.Visibility == Visibility.Visible ? CaptionText.Text : null, ccSize = CaptionText.FontSize,
        chapters = _chapters.Count, vpos = _video?.PlaybackSession.Position.TotalSeconds, apos = _audio?.PlaybackSession.Position.TotalSeconds,
        audioPlayerMuted = _audio?.IsMuted, recoveries = _recoveries.Count, qualities = _qualities.Select(q => q.Label),
    };

    public object? TestDo(string line)
    {
        var p = line.Split(' ', 2);
        var a = p.Length > 1 ? p[1] : "";
        double N() => double.Parse(a, System.Globalization.CultureInfo.InvariantCulture);
        switch (p[0])
        {
            case "seek": SeekTo(TimeSpan.FromSeconds(N())); return "ok";
            case "play": Play(); return "ok";

            case "lead": AmbientGlow.LeadMs = N(); StopAmbient(true); return "ok";
            case "glow": return _ambient == null ? null : new
            {
                restarts = _ambient.Restarts, crop = _ambient.Crop, running = _ambient.IsRunning, frames = _ambient.Frames, dropped = _ambient.Dropped, ms = _ambient.LastFrameMs, failed = _ambient.Failed,
                offsetMs = (_ambient.PlayerPosition - Position).TotalMilliseconds, corners = GlowCorners.Visibility == Visibility.Visible,
                color = _glowBrushes.Select(b => $"{b.Color.R},{b.Color.G},{b.Color.B}"), caches = _ambientCaches.Count,
            };
            case "chapters": return _chapters.Select(c => c.Start.TotalSeconds);
            case "flash": return $"{FlashText.Text}";
            case "pause": Pause(); return "ok";
            case "mute": if (!_muted) ToggleMute(); return "ok";
            case "volume": VolumeSlider.Value = N(); return "ok";
            case "loop": Loop = a == "1"; return "ok";
            case "rate": SetRate(N()); return "ok";
            case "quality": _ = SwitchQualityAsync(_qualities.First(q => q.Label == a)); return "ok";
            case "livequality": _ = SwitchLiveQualityAsync(_liveVariants.First(v => v.Height == (int)N())); return "ok";
            case "audio": _ = SwitchAudioTrackAsync(_audioTracks.First(t => t.Label.StartsWith(a))); return "ok";
            case "tracks": return _audioTracks.Select(t => $"{t.Rank} {t.Label}");
            case "cc": _ = SetCaptionTrackAsync(_ccManifest!.Tracks.First(t => t.Language.Code.StartsWith(a)), null); return "ok";
            case "translate":
                var src = _ccManifest!.Tracks[0];
                _ = SetCaptionTrackAsync(new ClosedCaptionTrackInfo(src.Url + "&tlang=" + a, new YoutubeExplode.Videos.ClosedCaptions.Language(a, a), true), a);
                return "ok";
            case "storyboard": _storyboard = LoadStoryboardAsync(_videoId!); return "ok";
            case "storyboardresult": return _storyboard is { IsCompleted: true } t ? t.Result?.ToString() : "pending";
            case "upnextplay": UpNextPlay_Click(this, new RoutedEventArgs()); return "ok";
            case "gear": Settings_Click(this, new RoutedEventArgs()); return "ok";
            case "fail": foreach (var c in _caches) c.Dispose(); _recoveries.Clear(); var was = _lastPos.TotalSeconds; _ = ReloadAsync(_lastPos, true); return was;
            case "audiomenu": var m = new MenuFlyout(); FillAudioMenu(m.Items); return m.Items.Select(i => i switch { ToggleMenuFlyoutItem x => (x.IsChecked ? "[x] " : "[ ] ") + x.Text, RadioMenuFlyoutItem r => (r.IsChecked ? "(o) " : "( ) ") + r.Text, _ => "---" });
            default: return "unknown";
        }
    }
#endif
}
