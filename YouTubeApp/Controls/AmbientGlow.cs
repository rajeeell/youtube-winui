using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using YouTubeApp.Services;

namespace YouTubeApp.Controls;

/// <summary>
/// Ambient light: a glow in the video's colours around the player, updated with every frame. It plays its own tiny
/// (144p) copy of the video in step with the main one, takes each decoded frame, blurs it and shows it behind the
/// player. It has a clock of its own, so it can't hold up or disturb the main video, and if any of this fails there
/// is simply no glow.
/// </summary>
public sealed partial class AmbientGlow : Grid
{
    /// <summary>How far the glow reaches beyond the player.</summary>
    public const double Reach = 110;

    /// <summary>
    /// Getting a frame from the decoder onto the screen this way takes longer than it does for the main video, so
    /// the small copy runs this much ahead and both change at the same moment.
    /// </summary>
    public static double LeadMs { get; set; } = 70;

    const int FrameW = 48, FrameH = 27;   // what each frame is shrunk to
    const int CanvasW = 96;               // the blurred picture, stretched smoothly over the whole area

    readonly Image _image = new() { Stretch = Stretch.Fill };
    readonly object _gate = new();

    MediaPlayer? _player;
    VideoFrame? _surface;
    MediaTimelineController? _clock;   // its own; live streams have none and are steered by playback rate instead
    bool _opened;
    Action? _unhook;
    int _restarts;
    Func<MediaSource>? _source;
    DateTime _lastSync, _lastFrameAt, _playingSince;
    int _session;              // frames of an earlier video are dropped
    int _busy, _uiPending;
    byte[] _frame = new byte[FrameW * FrameH * 4];

    // written on the UI thread, read on the frame thread (under _gate)
    int _canvasH, _marginX, _marginY;
    float[] _buf = [], _tmp = [];
    byte[] _out = [];
    WriteableBitmap? _bitmap;

    /// <summary>The glow's colour at the player's four corners (TL, TR, BL, BR), premultiplied; null when there is no glow.</summary>
    public Action<Windows.UI.Color[]?>? CornersChanged { get; set; }

    public bool IsRunning => _player != null;
    public long Frames { get; private set; }
    public long Dropped { get; private set; }
    public TimeSpan PlayerPosition => _clock?.Position ?? _player?.PlaybackSession.Position ?? TimeSpan.Zero;
    public int Restarts => _restarts;
    public string Crop => $"{_crop.X0}-{_crop.X1} x {_crop.Y0}-{_crop.Y1}";
    public double LastFrameMs { get; private set; }

    public AmbientGlow()
    {
#if TESTHOOKS
        TestHooks.Track(this);
#endif
        IsHitTestVisible = false;
        Children.Add(_image);
    }

    /// <summary>The player's size changed: the glow covers it plus Reach on every side.</summary>
    public void SetPlayerSize(double width, double height)
    {
        if (width < 50 || height < 50) return;
        Margin = new Thickness(-Reach);
        Height = height + 2 * Reach;
        var scale = CanvasW / (width + 2 * Reach);
        lock (_gate)
        {
            var h = Math.Clamp((int)Math.Round((height + 2 * Reach) * scale), 16, 400);
            _marginX = Math.Max(1, (int)Math.Round(Reach * scale));
            _marginY = _marginX;
            if (h == _canvasH && _bitmap != null) return;
            _canvasH = h;
            _buf = new float[CanvasW * h * 4];
            _tmp = new float[CanvasW * h * 4];
            _out = new byte[CanvasW * h * 4];
            _bitmap = new WriteableBitmap(CanvasW, h);
            _image.Source = _bitmap;
        }
    }

    /// <summary>Starts the small copy; call Follow() regularly to keep it in step with the main video.</summary>
    public void Start(Func<MediaSource> source, bool live)
    {
        Stop(keepPicture: true);
        try
        {
            var session = ++_session;
            _source = source;
            _surface = VideoFrame.CreateAsDirect3D11SurfaceBacked(DirectXPixelFormat.B8G8R8A8UIntNormalized, FrameW, FrameH);
            var p = new MediaPlayer { AutoPlay = false, IsMuted = true, IsVideoFrameServerEnabled = true };
            p.CommandManager.IsEnabled = false;
            if (!live) p.TimelineController = _clock = new MediaTimelineController();
            Windows.Foundation.TypedEventHandler<MediaPlayer, object> onFrame = (s, _) => OnFrame(s, session);
            Windows.Foundation.TypedEventHandler<MediaPlayer, object> onOpened = (_, _) => DispatcherQueue?.TryEnqueue(() => { if (session == _session) { _opened = true; _playingSince = DateTime.UtcNow; } });
            Windows.Foundation.TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> onFailed = (_, e) => DispatcherQueue?.TryEnqueue(() =>
            {
                if (session != _session) return;
                Settings.Log($"Ambient light stopped: {e.Error}");
                Restart();
            });
            p.VideoFrameAvailable += onFrame;
            p.MediaOpened += onOpened;
            p.MediaFailed += onFailed;
            // Windows would keep these, and through them the whole page, forever (see VideoPlayer)
            _unhook = () => { p.VideoFrameAvailable -= onFrame; p.MediaOpened -= onOpened; p.MediaFailed -= onFailed; };
#if TESTHOOKS
            TestHooks.Track(p);
#endif
            p.Source = source();
            _player = p;
            _lastFrameAt = _playingSince = DateTime.UtcNow;
#if TESTHOOKS
            Settings.Log($"glow start {DateTime.Now:ss.fff}");
#endif
        }
        catch (Exception ex)
        {
            Settings.Log("Ambient light unavailable: " + ex.Message);
            Failed = true;
            Stop();
        }
    }

    /// <summary>It didn't work for this video; don't keep trying.</summary>
    public bool Failed { get; set; }

    /// <summary>A different video: start counting problems afresh.</summary>
    public void Reset()
    {
        Failed = false;
        _restarts = 0;
        _crop = (0, 0, FrameW, FrameH);
        _cropVotes = 0;
    }

    /// <summary>Tries again a few times, then goes without.</summary>
    void Restart()
    {
        if (++_restarts > 4 || _source is not { } source) { Failed = true; Settings.Log("Ambient light: giving up on this video"); Stop(); return; }
        var live = _clock == null;
        Start(source, live);
    }

    /// <summary>Keeps the small copy in step: same place (plus the head start), same speed, paused when it's paused.</summary>
    public void Follow(TimeSpan position, bool playing, double rate)
    {
        if (_player is not { } p || !_opened) return;
        var now = DateTime.UtcNow;
        if (!playing) _playingSince = now;
        else if (now - _lastFrameAt > TimeSpan.FromSeconds(3) && now - _playingSince > TimeSpan.FromSeconds(3))
        {
            Settings.Log("Ambient light: no frames, restarting it");
            Restart();
            return;
        }

        var lead = TimeSpan.FromMilliseconds(LeadMs * rate);
        if (_clock is { } clock)
        {
            if (!playing)
            {
                // paused: exactly the frame on screen
                if (clock.State == MediaTimelineControllerState.Running) clock.Pause();
                if (Math.Abs((clock.Position - position).TotalMilliseconds) > 20 && now - _lastSync > TimeSpan.FromMilliseconds(300)) { _lastSync = now; clock.Position = position; }
                return;
            }
            var off = (position + lead - clock.Position).TotalMilliseconds;
            if (clock.State != MediaTimelineControllerState.Running)
            {
                clock.ClockRate = rate;
                clock.Position = position + lead;
                clock.Resume();
            }
            else if (Math.Abs(off) > 400)
            {
                if (now - _lastSync < TimeSpan.FromMilliseconds(500)) return;   // give the last jump time to land
                _lastSync = now;
                clock.Position = position + lead;
            }
            else
            {
                // a little faster or slower until it fits: jumping would stutter
                var want = Math.Abs(off) > 3 ? rate * (1 + Math.Clamp(off / 800, -0.25, 0.25)) : rate;
                if (Math.Abs(clock.ClockRate - want) > 0.004) clock.ClockRate = want;
            }
            return;
        }

        var s = p.PlaybackSession;
        if (playing && s.PlaybackState is MediaPlaybackState.Paused or MediaPlaybackState.None) p.Play();
        else if (!playing && s.PlaybackState == MediaPlaybackState.Playing) p.Pause();
        // a live stream's smallest version reaches the screen later still (measured, like LeadMs)
        var behind = (position + lead - s.Position).TotalMilliseconds + 35;
        if (Math.Abs(behind) > 4000 && now - _lastSync > TimeSpan.FromSeconds(6))
        {
            _lastSync = now;
            s.Position = position + lead;
            return;
        }
        var speed = Math.Abs(behind) > 12 ? rate * (1 + Math.Clamp(behind / 1500, -0.3, 0.3)) : rate;
        if (Math.Abs(s.PlaybackRate - speed) > 0.01) s.PlaybackRate = speed;
    }

    /// <summary>Stops decoding. The last picture can stay while the same video reopens (a quality change, say).</summary>
    public void Stop(bool keepPicture = false)
    {
        _session++;
        var p = _player;
#if TESTHOOKS
        if (p != null) Settings.Log($"glow stop {DateTime.Now:ss.fff}");
#endif
        _player = null;
        _opened = false;
        try { if (_clock?.State == MediaTimelineControllerState.Running) _clock.Pause(); } catch { }
        try { _unhook?.Invoke(); } catch { }
        _unhook = null;
        if (p != null)
        {
            try { p.TimelineController = null; } catch { }
            try { var source = p.Source as IDisposable; p.Source = null; source?.Dispose(); } catch { }
            try { p.Dispose(); } catch { }
        }
        _clock = null;
        if (!keepPicture) _source = null;
        // a frame may be in use on another thread right now
        lock (_gate)
        {
            try { _surface?.Dispose(); } catch { }
            _surface = null;
        }
        if (keepPicture) return;
        lock (_gate)
        {
            Array.Clear(_out);
            if (_bitmap != null && _out.Length > 0)
            {
                using (var stream = _bitmap.PixelBuffer.AsStream()) stream.Write(_out, 0, _out.Length);
                _bitmap.Invalidate();
            }
        }
        CornersChanged?.Invoke(null);
    }

    // ---------- every frame (on a Media Foundation thread) ----------

    async void OnFrame(MediaPlayer sender, int session)
    {
        // still on the previous frame: come back for this one right after, so the newest always gets shown
        if (Interlocked.Exchange(ref _busy, 1) == 1) { Interlocked.Exchange(ref _again, 1); Dropped++; return; }
        try
        {
            do
            {
                Interlocked.Exchange(ref _again, 0);
                if (!await HandleFrameAsync(sender, session)) return;
            } while (Volatile.Read(ref _again) == 1);
        }
        catch (Exception ex)
        {
            if (session == _session && !Failed) { Failed = true; Settings.Log("Ambient light frame: " + ex.Message); }
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    int _again;

    async Task<bool> HandleFrameAsync(MediaPlayer sender, int session)
    {
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            VideoFrame? surface;
            lock (_gate)
            {
                surface = _surface;
                if (surface?.Direct3DSurface == null || session != _session) return false;
                sender.CopyFrameToVideoSurface(surface.Direct3DSurface);
            }
            using (var bmp = await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface.Direct3DSurface, BitmapAlphaMode.Ignore))
                bmp.CopyToBuffer(_frame.AsBuffer());
            lock (_gate)
            {
                if (session != _session || _canvasH == 0) return false;
                Paint();
            }
            Frames++;
            _lastFrameAt = DateTime.UtcNow;
            LastFrameMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (Interlocked.Exchange(ref _uiPending, 1) == 0 && DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => Show(session)) != true) _uiPending = 0;
        }
        return true;
    }

    (int X0, int Y0, int X1, int Y1) _crop = (0, 0, FrameW, FrameH);
    (int X0, int Y0, int X1, int Y1) _cropSeen;
    int _cropVotes;

    /// <summary>
    /// Black bars (4:3 or cinema pictures) would leave no light at the edges, so the light comes from the picture inside
    /// them. Only bars on both sides count, and only once they've stayed put: a dark scene isn't a bar.
    /// </summary>
    void FindBars()
    {
        bool Dark(int x, int y) { var i = (y * FrameW + x) * 4; return _frame[i] < 18 && _frame[i + 1] < 18 && _frame[i + 2] < 18; }
        bool DarkColumn(int x) { for (var y = 0; y < FrameH; y++) if (!Dark(x, y)) return false; return true; }
        bool DarkRow(int y) { for (var x = 0; x < FrameW; x++) if (!Dark(x, y)) return false; return true; }
        int l = 0, r = 0, t = 0, b = 0;
        while (l < FrameW / 2 && DarkColumn(l)) l++;
        if (l >= FrameW / 2) return;   // all black: nothing to learn from
        while (r < FrameW / 2 && DarkColumn(FrameW - 1 - r)) r++;
        while (t < FrameH / 2 && DarkRow(t)) t++;
        while (b < FrameH / 2 && DarkRow(FrameH - 1 - b)) b++;
        var bx = Math.Abs(l - r) <= 2 ? Math.Min(l, r) : 0;
        var by = Math.Abs(t - b) <= 2 ? Math.Min(t, b) : 0;
        // one more pixel: the edge of a bar is blended with the picture
        (int X0, int Y0, int X1, int Y1) seen = bx == 0 && by == 0 ? (0, 0, FrameW, FrameH)
            : (bx > 0 ? bx + 1 : 0, by > 0 ? by + 1 : 0, FrameW - (bx > 0 ? bx + 1 : 0), FrameH - (by > 0 ? by + 1 : 0));
        if (seen == _crop) { _cropVotes = 0; return; }
        // light where a bar was supposed to be: that can be believed at once
        if (seen.X0 < _crop.X0 || seen.Y0 < _crop.Y0) { _crop = (Math.Min(seen.X0, _crop.X0), Math.Min(seen.Y0, _crop.Y0), Math.Max(seen.X1, _crop.X1), Math.Max(seen.Y1, _crop.Y1)); _cropVotes = 0; return; }
        _cropVotes = seen == _cropSeen ? _cropVotes + 1 : 1;
        _cropSeen = seen;
        if (_cropVotes >= 20) { _crop = seen; _cropVotes = 0; }
    }

    /// <summary>Puts the frame where the player is, then blurs outwards.</summary>
    void Paint()
    {
        int w = CanvasW, h = _canvasH, mx = _marginX, my = _marginY;
        Array.Clear(_buf);
        int iw = w - 2 * mx, ih = h - 2 * my;
        if (iw < 2 || ih < 2) return;
        FindBars();
        var (cx, cy, cw, ch) = (_crop.X0, _crop.Y0, _crop.X1 - _crop.X0, _crop.Y1 - _crop.Y0);
        for (var y = 0; y < ih; y++)
        {
            var fy = cy + y * ch / ih;
            for (var x = 0; x < iw; x++)
            {
                var src = (fy * FrameW + cx + x * cw / iw) * 4;
                var dst = ((y + my) * w + x + mx) * 4;
                _buf[dst] = _frame[src];
                _buf[dst + 1] = _frame[src + 1];
                _buf[dst + 2] = _frame[src + 2];
                _buf[dst + 3] = 255;
            }
        }
        // three box blurs look like one smooth Gaussian, and reach about as far as the margin
        var r = Math.Max(1, (int)Math.Round(mx / 2.4));
        for (var pass = 0; pass < 3; pass++) { BlurRows(_buf, _tmp, w, h, r); BlurColumns(_tmp, _buf, w, h, r); }

        var strength = Settings.Current.Ambient switch { 1 => 0.7f, 2 => 1.15f, _ => 1.7f };
        for (var i = 0; i < _out.Length; i += 4)
        {
            // stronger, but never more opaque than solid, and premultiplied as XAML wants it
            var a = MathF.Min(255, _buf[i + 3] * strength);
            var k = _buf[i + 3] > 0.5f ? a / _buf[i + 3] : 0;
            float b = _buf[i] * k, g = _buf[i + 1] * k, rr = _buf[i + 2] * k;
            // a little more colourful than the picture, since blurring greys it
            var grey = (b + g + rr) / 3;
            _out[i] = (byte)Math.Clamp(grey + (b - grey) * 1.25f, 0, a);
            _out[i + 1] = (byte)Math.Clamp(grey + (g - grey) * 1.25f, 0, a);
            _out[i + 2] = (byte)Math.Clamp(grey + (rr - grey) * 1.25f, 0, a);
            _out[i + 3] = (byte)a;
        }
    }

    static void BlurRows(float[] src, float[] dst, int w, int h, int r)
    {
        var inv = 1f / (2 * r + 1);
        for (var y = 0; y < h; y++)
            for (var c = 0; c < 4; c++)
            {
                float sum = 0;
                for (var x = 0; x <= r && x < w; x++) sum += src[(y * w + x) * 4 + c];
                for (var x = 0; x < w; x++)
                {
                    dst[(y * w + x) * 4 + c] = sum * inv;
                    if (x + r + 1 < w) sum += src[(y * w + x + r + 1) * 4 + c];
                    if (x - r >= 0) sum -= src[(y * w + x - r) * 4 + c];
                }
            }
    }

    static void BlurColumns(float[] src, float[] dst, int w, int h, int r)
    {
        var inv = 1f / (2 * r + 1);
        for (var x = 0; x < w; x++)
            for (var c = 0; c < 4; c++)
            {
                float sum = 0;
                for (var y = 0; y <= r && y < h; y++) sum += src[(y * w + x) * 4 + c];
                for (var y = 0; y < h; y++)
                {
                    dst[(y * w + x) * 4 + c] = sum * inv;
                    if (y + r + 1 < h) sum += src[((y + r + 1) * w + x) * 4 + c];
                    if (y - r >= 0) sum -= src[((y - r) * w + x) * 4 + c];
                }
            }
    }

    void Show(int session)
    {
        Interlocked.Exchange(ref _uiPending, 0);
        Windows.UI.Color[] corners;
        lock (_gate)
        {
            if (session != _session || _bitmap == null || _out.Length != _bitmap.PixelWidth * _bitmap.PixelHeight * 4) return;
            using (var stream = _bitmap.PixelBuffer.AsStream()) stream.Write(_out, 0, _out.Length);
            Windows.UI.Color At(int x, int y)
            {
                var i = (y * CanvasW + x) * 4;
                return Windows.UI.Color.FromArgb(_out[i + 3], _out[i + 2], _out[i + 1], _out[i]);
            }
            int l = _marginX, t = _marginY, r = CanvasW - _marginX - 1, b = _canvasH - _marginY - 1;
            corners = [At(l, t), At(r, t), At(l, b), At(r, b)];
        }
        _bitmap.Invalidate();
        CornersChanged?.Invoke(corners);
    }
}
