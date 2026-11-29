using System.Collections.Concurrent;
using System.Net.Http;
using System.Xml.Linq;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// Builds a "latest from your subscriptions" feed from each channel's public RSS feed
/// (no API quota used), then fills in durations/views with one cheap Data API call per 50 videos.
/// </summary>
public static class FeedService
{
    static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    static readonly XNamespace YtNs = "http://www.youtube.com/xml/schemas/2015";
    static readonly XNamespace Media = "http://search.yahoo.com/mrss/";

    static List<VideoItem>? _cache;
    static DateTime _cachedAt;

    public static void Invalidate() => _cache = null;

    public static async Task<List<VideoItem>> GetFeedAsync(IReadOnlyList<ChannelItem> subs, CancellationToken ct, bool force = false)
    {
        if (!force && _cache != null && DateTime.UtcNow - _cachedAt < TimeSpan.FromMinutes(10)) return _cache;

        var bag = new ConcurrentBag<(DateTimeOffset When, VideoItem Item)>();
        using var gate = new SemaphoreSlim(12);
        var failed = 0;
        await Task.WhenAll(subs.Select(async s =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var xml = await Yt.Http.GetStringAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={s.Id}", ct);
                foreach (var e in XDocument.Parse(xml).Root!.Elements(Atom + "entry"))
                {
                    var id = (string?)e.Element(YtNs + "videoId");
                    if (id == null) continue;
                    var when = DateTimeOffset.TryParse((string?)e.Element(Atom + "published"), out var p) ? p : DateTimeOffset.MinValue;
                    var views = (string?)e.Element(Media + "group")?.Element(Media + "community")?.Element(Media + "statistics")?.Attribute("views");
                    bag.Add((when, new VideoItem
                    {
                        Id = id,
                        Title = (string?)e.Element(Atom + "title") ?? "",
                        ChannelId = s.Id,
                        ChannelTitle = (string?)e.Element(Atom + "author")?.Element(Atom + "name") ?? s.Title,
                        Thumbnail = VideoItem.ThumbFor(id),
                        Published = when,
                        Meta = Fmt.Join(ulong.TryParse(views, out var v) ? Fmt.Views(v) : null, Fmt.Ago(when)),
                    }));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Interlocked.Increment(ref failed); /* skip channels whose feed fails */ }
            finally { gate.Release(); }
        }));

        if (bag.IsEmpty && failed > 0) throw new HttpRequestException("Couldn't load your subscriptions feed. Check your connection.");
        var list = bag.OrderByDescending(x => x.When).Select(x => x.Item).Take(300).ToList();
        if (DataApi.Available)
        {
            try
            {
                var details = await DataApi.VideosAsync(list.Select(v => v.Id).ToList(), ct);
                foreach (var v in list)
                    if (details.TryGetValue(v.Id, out var d)) { v.Duration = d.Duration; v.IsLive = d.IsLive; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("Feed details failed: " + ex.Message); }
        }
        _cache = list;
        _cachedAt = DateTime.UtcNow;
        return list;
    }
}
