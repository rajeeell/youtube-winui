using System.Net.Http;
using System.Text.Json;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Playlists;
using YoutubeExplode.Search;
using YoutubeExplode.Videos.Streams;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>Public (no sign-in) YouTube access: search, video info, streams, channels, playlists.</summary>
public static class Yt
{
    public static YoutubeClient Client { get; } = new(new HttpClient(new YtHttpHandler()) { Timeout = TimeSpan.FromSeconds(30) });

    // ---------- stream lists ----------

    static readonly Dictionary<string, (DateTime At, Task<StreamManifest> Task)> Manifests = new();

    /// <summary>A video's streams. Fetched once and kept for a few minutes, so a prefetch and the player share it.</summary>
    public static Task<StreamManifest> ManifestAsync(string videoId, CancellationToken ct)
    {
        Task<StreamManifest> task;
        lock (Manifests)
        {
            foreach (var old in Manifests.Where(m => DateTime.UtcNow - m.Value.At > TimeSpan.FromMinutes(5) || m.Value.Task.IsFaulted || m.Value.Task.IsCanceled)
                         .Select(m => m.Key).ToList()) Manifests.Remove(old);
            if (!Manifests.TryGetValue(videoId, out var known))
                Manifests[videoId] = known = (DateTime.UtcNow, Client.Videos.Streams.GetManifestAsync(videoId).AsTask());
            task = known.Task;
        }
        return task.WaitAsync(ct);
    }

    /// <summary>Gets a video's streams ready before they're needed.</summary>
    public static void Prefetch(string videoId) =>
        _ = ManifestAsync(videoId, CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>The stream URLs stopped working: ask YouTube again next time.</summary>
    public static void ForgetManifest(string videoId) { lock (Manifests) Manifests.Remove(videoId); }

    public static HttpClient Http { get; } = CreateHttp();

    static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return h;
    }

    public static Uri? BestThumb(IReadOnlyList<Thumbnail> thumbs, int targetWidth = 240)
    {
        var t = thumbs.Where(x => x.Resolution.Width >= targetWidth).OrderBy(x => x.Resolution.Width).FirstOrDefault()
                ?? thumbs.OrderByDescending(x => x.Resolution.Width).FirstOrDefault();
        return Fmt.Url(t?.Url);
    }

    public static object? FromSearch(ISearchResult r) => r switch
    {
        VideoSearchResult v => new VideoItem
        {
            Id = v.Id.Value,
            Title = v.Title,
            ChannelId = v.Author.ChannelId.Value,
            ChannelTitle = v.Author.ChannelTitle,
            Duration = Fmt.Duration(v.Duration),
            IsLive = v.Duration is null,
            Thumbnail = VideoItem.ThumbFor(v.Id.Value),
        },
        ChannelSearchResult c => new ChannelItem
        {
            Id = c.Id.Value,
            Title = c.Title,
            Thumbnail = BestThumb(c.Thumbnails, 160),
            Subtitle = "Channel",
        },
        PlaylistSearchResult p => new PlaylistCardItem
        {
            Id = p.Id.Value,
            Title = p.Title,
            Thumbnail = BestThumb(p.Thumbnails, 320),
            Subtitle = p.Author?.ChannelTitle is { } a ? $"Playlist  •  {a}" : "Playlist",
        },
        _ => null,
    };

    public static VideoItem FromPlaylistVideo(PlaylistVideo v) => new()
    {
        Id = v.Id.Value,
        Title = v.Title,
        ChannelId = v.Author.ChannelId.Value,
        ChannelTitle = v.Author.ChannelTitle,
        Duration = Fmt.Duration(v.Duration),
        Thumbnail = VideoItem.ThumbFor(v.Id.Value),
    };

    /// <summary>Search-box suggestions (same endpoint YouTube's own search box uses).</summary>
    public static async Task<IReadOnlyList<string>> SuggestAsync(string query, CancellationToken ct)
    {
        var url = $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={Uri.EscapeDataString(query)}";
        var bytes = await Http.GetByteArrayAsync(url, ct);
        string json;
        try { json = new System.Text.UTF8Encoding(false, true).GetString(bytes); }
        catch { json = System.Text.Encoding.Latin1.GetString(bytes); }
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement[1].EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).Take(10).ToList();
    }
}
