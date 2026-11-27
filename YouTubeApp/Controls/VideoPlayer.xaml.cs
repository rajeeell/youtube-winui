using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using YoutubeExplode.Videos.Streams;
using YouTubeApp.Services;

namespace YouTubeApp.Controls;

/// <summary>
/// Native (Media Foundation) YouTube player. YouTube serves HD video and audio as separate streams,
/// so this drives two MediaPlayers locked to one MediaTimelineController clock. Falls back to a
/// single combined stream, and uses HLS for live streams.
/// </summary>
public sealed partial class VideoPlayer : UserControl
{
    sealed record Quality(string Label, int Height, List<IVideoStreamInfo> Candidates);

    MediaPlayer? _video, _audio;
    MediaTimelineController? _clock;
    bool _synced, _live, _wantPlay, _autoPaused, _ended, _updatingSlider, _disposed, _opening, _muted;
    volatile bool _vBuf, _aBuf;
    DateTime _stallStart, _lastSeek;
    double _pendingSeek = -1, _rate = 1.0;

    readonly DispatcherQueueTimer _tick, _hide, _seekDebounce;
    CancellationTokenSource _loadCts = new();

    string? _videoId;
    bool _isLiveHint;
    StreamManifest? _manifest;
    IStreamInfo? _audioStream;
    List<Quality> _qualities = new();
    Quality? _current;

    public event EventHandler? FullscreenToggleRequested;
    public event EventHandler? MediaEnded;

    public VideoPlayer()
    {
        InitializeComponent();
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(250);
        _tick.Tick += (_, _) => Tick();

        _hide = DispatcherQueue.CreateTimer();
        _hide.Interval = TimeSpan.FromSeconds(3);
        _hide.IsRepeating = false;
        _hide.Tick += (_, _) => { if (_wantPlay) ShowControls(false); };

        _seekDebounce = DispatcherQueue.CreateTimer();
        _seekDebounce.Interval = TimeSpan.FromMilliseconds(150);
        _seekDebounce.IsRepeating = false;
        _seekDebounce.Tick += (_, _) => { if (_pendingSeek >= 0) { SeekTo(TimeSpan.FromSeconds(_pendingSeek)); _pendingSeek = -1; } };

        _updatingSlider = true;
        VolumeSlider.Value = Math.Round(Settings.Current.Volume * 100);
        _updatingSlider = false;
        BuildSpeedMenu();
    }

    // ================= public API =================

    public TimeSpan Position => _video == null ? TimeSpan.Zero : _synced && _clock != null ? _clock.Position : _video.PlaybackSession.Position;
    public bool IsLive => _live;

    public bool IsFullscreen
    {
        set => FullscreenIcon.Glyph = value ? "" : "";
    }

    public async Task LoadAsync(string videoId, bool isLive, TimeSpan start)
    {
        _videoId = videoId;
        _isLiveHint = isLive;
        _loadCts.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        Poster.Source = new BitmapImage(new Uri($"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg"));
        Poster.Visibility = Visibility.Visible;
        ShowError(null);
        SetOpening(true);
        try
        {
            if (isLive)
            {
                var hls = await Yt.Client.Videos.Streams.GetHttpLiveStreamUrlAsync(videoId, ct);
                await OpenLiveAsync(hls, ct);
                return;
            }

            _manifest = await Yt.Client.Videos.Streams.GetManifestAsync(videoId, ct);
            BuildQualities(_manifest);
            var preferred = _qualities.FirstOrDefault(q => q.Height <= Settings.Current.PreferredQuality) ?? _qualities.LastOrDefault();
            if (preferred == null || _audioStream == null || !await OpenQualityAsync(preferred, start, play: true, ct))
            {
                if (!await OpenMuxedAsync(start, ct))
                    ShowError("This video can't be played. It may be age-restricted, private, or blocked in your region.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Settings.Log("Player load: " + ex);
            ShowError(ex.Message);
        }
        finally
        {
            if (!ct.IsCancellationRequested) SetOpening(false);
        }
    }

    public void TogglePlay() { if (_wantPlay) Pause(); else Play(); }

    public void Play()
    {
        if (_video == null) return;
        if (_ended) { _ended = false; SeekTo(TimeSpan.Zero); }
        _wantPlay = true;
        if (_synced && _clock != null)
        {
            if (_clock.State != MediaTimelineControllerState.Running) _clock.Resume();
        }
        else _video.Play();
        UpdatePlayIcon();
        PokeControls();
    }

    public void Pause()
    {
        if (_video == null) return;
        _wantPlay = false;
        _autoPaused = false;
        if (_synced && _clock != null) _clock.Pause();
        else _video.Pause();
        UpdatePlayIcon();
        ShowControls(true);
    }

    public void SeekBy(double seconds) => SeekTo(Position + TimeSpan.FromSeconds(seconds));

    public void SeekTo(TimeSpan t)
    {
        if (_video == null || _live) return;
        var dur = Duration;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (dur > TimeSpan.Zero && t > dur) t = dur - TimeSpan.FromSeconds(0.5);
        _ended = false;
        _lastSeek = DateTime.UtcNow;
        if (_synced && _clock != null) _clock.Position = t;
        else _video.PlaybackSession.Position = t;
        PokeControls();
    }

    public void ToggleMute()
    {
        _muted = !_muted;
        ApplyVolume();
    }

    public void ChangeVolume(double delta) => VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadCts.Cancel();
        _tick.Stop();
        _hide.Stop();
        _seekDebounce.Stop();
        TearDown();
    }

    // ================= opening media =================

    TimeSpan Duration
    {
        get
        {
            if (_video == null) return TimeSpan.Zero;
            if (_synced && _clock?.Duration is { } d) return d;
            return _video.PlaybackSession.NaturalDuration;
        }
    }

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

    readonly HashSet<string> _badStreams = new();
    IVideoStreamInfo? _currentVideoStream;
    bool _recovering;

    /// <summary>The video track ran to its end while the clock is near the start: that codec doesn't work here.</summary>
    async Task RecoverFromBadVideoAsync()
    {
        if (_recovering || _currentVideoStream == null || _current == null) return;
        _recovering = true;
        try
        {
            Settings.Log($"Video track ended early ({_currentVideoStream.VideoCodec}); trying another codec");
            _badStreams.Add(_currentVideoStream.Url);
            var pos = Position;
            SetOpening(true);
            if (!await OpenQualityAsync(_current, pos, _wantPlay, _loadCts.Token) && !await OpenMuxedAsync(pos, _loadCts.Token))
                ShowError("This video can't be played on this PC. Installing \"VP9 Video Extensions\" from the Microsoft Store may help.");
        }
        catch (OperationCanceledException) { }
        finally { SetOpening(false); _recovering = false; }
    }

    void BuildQualities(StreamManifest m)
    {
        _qualities = m.GetVideoOnlyStreams()
            .GroupBy(s => s.VideoQuality.Label)
            .Select(g => new Quality(g.Key, g.First().VideoQuality.MaxHeight,
                g.OrderBy(CodecRank).ThenByDescending(s => s.Bitrate.BitsPerSecond).Cast<IVideoStreamInfo>().ToList()))
            .OrderByDescending(q => q.Height).ThenByDescending(q => q.Label)
            .ToList();

        var audios = m.GetAudioOnlyStreams().ToList();
        var defaults = audios.Where(a => a.IsAudioLanguageDefault != false).ToList();
        if (defaults.Count > 0) audios = defaults;
        _audioStream =
            audios.Where(a => a.Container == Container.Mp4 && a.AudioCodec.StartsWith("mp4a.40.2")).MaxBy(a => a.Bitrate.BitsPerSecond)
            ?? audios.Where(a => a.Container == Container.Mp4).MaxBy(a => a.Bitrate.BitsPerSecond)
            ?? (IStreamInfo?)audios.MaxBy(a => a.Bitrate.BitsPerSecond);

        BuildQualityMenu();
    }

    async Task<bool> OpenQualityAsync(Quality start, TimeSpan position, bool play, CancellationToken ct)
    {
        // Try the requested quality, then fall back to lower ones (e.g. if a codec isn't installed).
        foreach (var q in _qualities.SkipWhile(q => q != start))
        {
            foreach (var candidate in q.Candidates.Where(c => !_badStreams.Contains(c.Url)))
            {
                ct.ThrowIfCancellationRequested();
                if (await OpenSyncedAsync(candidate, _audioStream!, position, play, ct))
                {
                    _currentVideoStream = candidate;
                    Settings.Log($"Playing {_videoId} {q.Label} {candidate.VideoCodec} + {_audioStream}");
                    _current = q;
                    QualityText.Text = q.Label;
                    BuildQualityMenu();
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
        if (ct.IsCancellationRequested || _video != v) return false;
        if (!results[0] || !results[1]) { TearDown(); return false; }

        var dur = v.PlaybackSession.NaturalDuration;
        if (dur > TimeSpan.Zero) clock.Duration = dur;
        clock.ClockRate = _rate;
        clock.Ended += (_, _) => DispatcherQueue.TryEnqueue(OnEnded);
        clock.Start();
        if (position > TimeSpan.FromSeconds(1)) clock.Position = position;
        if (!play) clock.Pause();
        _wantPlay = play;
        AfterOpened();
        return true;
    }

    async Task<bool> OpenMuxedAsync(TimeSpan position, CancellationToken ct)
    {
        var muxed = _manifest?.GetMuxedStreams().OrderByDescending(s => s.VideoQuality.MaxHeight).FirstOrDefault();
        if (muxed == null) return false;
        var ok = await OpenSingleAsync(() => SourceFor(muxed, isVideo: true), position, ct);
        if (ok) { QualityText.Text = muxed.VideoQuality.Label; QualityButton.Flyout = null; }
        return ok;
    }

    async Task OpenLiveAsync(string hlsUrl, CancellationToken ct)
    {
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
            LiveBadge.Visibility = Visibility.Visible;
            SeekBar.Visibility = Visibility.Collapsed;
            QualityText.Text = "Auto";
            QualityButton.Flyout = null;
        }
        else ShowError("Couldn't open this live stream.");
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
        p.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(OnEnded);
        if (position > TimeSpan.FromSeconds(1)) p.PlaybackSession.Position = position;
        p.PlaybackSession.PlaybackRate = _rate;
        p.Play();
        _wantPlay = true;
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

    readonly List<ChunkCache> _caches = new();

    MediaPlayer CreatePlayer(MediaTimelineController? clock, bool isVideo)
    {
        var p = new MediaPlayer { AutoPlay = false, AudioCategory = MediaPlayerAudioCategory.Movie };
        if (clock != null)
        {
            p.CommandManager.IsEnabled = false;
            p.TimelineController = clock;
            if (isVideo) p.IsMuted = true;
        }
        p.PlaybackSession.BufferingStarted += (_, _) => { if (isVideo) _vBuf = true; else _aBuf = true; };
        p.PlaybackSession.BufferingEnded += (_, _) => { if (isVideo) _vBuf = false; else _aBuf = false; };
        p.MediaFailed += (_, e) =>
        {
            Settings.Log($"MediaFailed ({(isVideo ? "video" : "audio")}): {e.Error} {e.ErrorMessage} 0x{e.ExtendedErrorCode?.HResult:X}");
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_opening && (_video == p || _audio == p))
                    ShowError("Playback stopped: " + (string.IsNullOrEmpty(e.ErrorMessage) ? e.Error.ToString() : e.ErrorMessage));
            });
        };
        return p;
    }

    static async Task<bool> WaitOpenedAsync(MediaPlayer p)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        p.MediaOpened += (_, _) => tcs.TrySetResult(true);
        p.MediaFailed += (_, _) => tcs.TrySetResult(false);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        return done == tcs.Task && tcs.Task.Result;
    }

    void AfterOpened()
    {
        _ended = false;
        Poster.Visibility = Visibility.Collapsed;
        ApplyVolume();
        UpdatePlayIcon();
        _tick.Start();
        PokeControls();
    }

    void TearDown()
    {
        _tick.Stop();
        try { _clock?.Pause(); } catch { }
        var v = _video; var a = _audio;
        _video = null; _audio = null; _clock = null;
        _vBuf = _aBuf = false; _autoPaused = false;
        try { Element.SetMediaPlayer(null); } catch { }
        try { v?.Dispose(); } catch { }
        try { a?.Dispose(); } catch { }
        foreach (var c in _caches) c.Dispose();
        _caches.Clear();
    }

    void OnEnded()
    {
        _ended = true;
        _wantPlay = false;
        _clock?.Pause();
        UpdatePlayIcon();
        ShowControls(true);
        MediaEnded?.Invoke(this, EventArgs.Empty);
    }

    async Task SwitchQualityAsync(Quality q)
    {
        if (q == _current || _manifest == null) return;
        var pos = Position;
        var play = _wantPlay;
        var ct = _loadCts.Token;
        SetOpening(true);
        try
        {
            if (!await OpenQualityAsync(q, pos, play, ct)) ShowError($"Couldn't play {q.Label}.");
        }
        catch (OperationCanceledException) { }
        finally { SetOpening(false); }
    }

    // ================= clock / UI loop =================

    void Tick()
    {
        if (_video == null) return;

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

        if (_synced && _clock != null && !_opening && !_recovering)
        {
            var vpos = _video.PlaybackSession.Position;
            var vdur = _video.PlaybackSession.NaturalDuration;
            if (vdur > TimeSpan.FromSeconds(10) && vpos >= vdur - TimeSpan.FromSeconds(1) && _clock.Position < vdur - TimeSpan.FromSeconds(5))
            {
                _ = RecoverFromBadVideoAsync();
                return;
            }
        }

        var state = _video.PlaybackSession.PlaybackState;
        var spinning = _opening || (_synced ? _vBuf || _aBuf : state is MediaPlaybackState.Buffering or MediaPlaybackState.Opening);
        Spinner.IsActive = spinning;

        if (!_synced && !_ended) _wantPlay = state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;

        var pos = Position;
        var dur = Duration;
        if (!_live && _pendingSeek < 0 && DateTime.UtcNow - _lastSeek > TimeSpan.FromMilliseconds(400))
        {
            _updatingSlider = true;
            SeekBar.Maximum = Math.Max(1, dur.TotalSeconds);
            SeekBar.Value = Math.Min(pos.TotalSeconds, SeekBar.Maximum);
            _updatingSlider = false;
        }
        TimeText.Text = _live ? "Live" : $"{Fmt.Duration(pos)} / {Fmt.Duration(dur)}";
        UpdatePlayIcon();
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
        if (message != null) { Spinner.IsActive = false; ShowControls(true); }
    }

    void UpdatePlayIcon() => PlayIcon.Glyph = _ended ? "" : _wantPlay ? "" : "";

    void ApplyVolume()
    {
        var vol = VolumeSlider.Value / 100.0;
        var target = _synced ? _audio : _video;
        if (target != null)
        {
            target.Volume = vol;
            target.IsMuted = _muted;
        }
        VolumeIcon.Glyph = _muted || vol == 0 ? "" : vol < 0.34 ? "" : vol < 0.67 ? "" : "";
    }

    // ================= controls =================

    void ShowControls(bool show)
    {
        ControlsPanel.Opacity = show ? 1 : 0;
        ControlsPanel.IsHitTestVisible = show;
    }

    void PokeControls()
    {
        ShowControls(true);
        _hide.Stop();
        _hide.Start();
    }

    void Root_PointerMoved(object sender, PointerRoutedEventArgs e) => PokeControls();
    void Root_PointerExited(object sender, PointerRoutedEventArgs e) { if (_wantPlay) ShowControls(false); }

    void HitArea_Tapped(object sender, TappedRoutedEventArgs e) => TogglePlay();
    void HitArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        TogglePlay(); // undo the single tap that preceded the double tap
        FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();
    void Back10_Click(object sender, RoutedEventArgs e) => SeekBy(-10);
    void Forward10_Click(object sender, RoutedEventArgs e) => SeekBy(10);
    void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();
    void Fullscreen_Click(object sender, RoutedEventArgs e) => FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);

    void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_videoId == null) return;
        var pos = Position;
        _ = LoadAsync(_videoId, _isLiveHint, pos);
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

    void BuildSpeedMenu()
    {
        var menu = new MenuFlyout();
        foreach (var r in new[] { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var item = new RadioMenuFlyoutItem { Text = r == 1.0 ? "Normal" : $"{r}x", GroupName = "speed", IsChecked = r == _rate };
            item.Click += (_, _) =>
            {
                _rate = r;
                SpeedText.Text = $"{r}x";
                if (_synced && _clock != null) _clock.ClockRate = r;
                else if (_video != null) _video.PlaybackSession.PlaybackRate = r;
            };
            menu.Items.Add(item);
        }
        SpeedButton.Flyout = menu;
    }

    void BuildQualityMenu()
    {
        var menu = new MenuFlyout();
        foreach (var q in _qualities)
        {
            var codec = q.Candidates[0].VideoCodec.Split('.')[0];
            var item = new RadioMenuFlyoutItem { Text = $"{q.Label}   ({codec})", GroupName = "quality", IsChecked = q == _current };
            item.Click += async (_, _) => await SwitchQualityAsync(q);
            menu.Items.Add(item);
        }
        QualityButton.Flyout = menu;
    }
}
