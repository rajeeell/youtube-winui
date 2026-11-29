using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// Builds a personal "For you" feed (YouTube doesn't give its own recommendations to other apps).
/// Seeds come from what you watch in FluentTube and the videos you've liked; for each seed we fetch
/// YouTube's related videos (anonymously) and rank candidates by how many seeds point to them, how much
/// you watch that channel, and whether you're subscribed. Watched, "Not interested" and blocked-channel
/// videos are removed, and no channel takes over the feed.
/// </summary>
public static class RecommendationService
{
    const int MaxSeeds = 14;
    const int PerChannelCap = 3;

    static List<VideoItem>? _cache;
    static DateTime _cachedAt;

    public static void Invalidate() => _cache = null;

    sealed record Seed(string Id, double Weight);

    sealed class Candidate(VideoItem item)
    {
        public VideoItem Item { get; } = item;
        public double Score;
        public int Seeds;
    }

    public static async Task<List<VideoItem>> BuildAsync(CancellationToken ct, bool force = false)
    {
        if (!force && _cache != null && DateTime.UtcNow - _cachedAt < TimeSpan.FromMinutes(30)) return _cache;

        var history = LocalLibrary.History;
        var prefs = LocalLibrary.Prefs;

        // ---- how much you like each channel (from watch history) ----
        var channelAffinity = new Dictionary<string, double>();
        foreach (var h in history.Take(2000))
        {
            if (string.IsNullOrEmpty(h.ChannelId)) continue;
            var age = (DateTimeOffset.Now - h.When).TotalDays;
            var completion = h.Imported ? 0.5 : h.Duration > 0 ? Math.Clamp(h.Position / h.Duration, 0, 1) : 0.3;
            channelAffinity[h.ChannelId] = channelAffinity.GetValueOrDefault(h.ChannelId)
                                           + (0.3 + completion) * Math.Exp(-age / 45);
        }

        // ---- seeds: recent, well-watched history + liked videos ----
        var seeds = new List<Seed>();
        foreach (var h in history.Take(60))
        {
            var completion = h.Imported ? 0.5 : h.Duration > 0 ? h.Position / h.Duration : 0;
            if (!h.Imported && completion < 0.2 && h.Position < 60) continue;   // barely watched: weak signal
            var age = (DateTimeOffset.Now - h.When).TotalDays;
            seeds.Add(new Seed(h.Id, (0.6 + Math.Min(completion, 1)) * Math.Exp(-age / 14)));
        }
        seeds = seeds.OrderByDescending(s => s.Weight).Take(9).ToList();

        var liked = new List<VideoItem>();
        if (DataApi.Available)
        {
            try
            {
                var (items, _) = await DataApi.LikedAsync(null, ct);
                liked = items.OfType<VideoItem>().ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("For you: liked videos failed: " + ex.Message); }
        }
        foreach (var (v, i) in liked.Select((v, i) => (v, i)))
        {
            if (seeds.Count >= MaxSeeds) break;
            if (seeds.Any(s => s.Id == v.Id)) continue;
            seeds.Add(new Seed(v.Id, 0.9 / (1 + i * 0.1)));
            if (!string.IsNullOrEmpty(v.ChannelId))
                channelAffinity[v.ChannelId] = channelAffinity.GetValueOrDefault(v.ChannelId) + 0.5;
        }
        if (seeds.Count == 0) return _cache = new();

        // ---- subscriptions boost ----
        var subscribed = new HashSet<string>();
        if (DataApi.Available)
        {
            try { foreach (var c in await DataApi.SubscriptionsAsync(ct)) subscribed.Add(c.Id); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("For you: subscriptions failed: " + ex.Message); }
        }

        // ---- gather related videos for every seed (anonymous) ----
        var candidates = new Dictionary<string, Candidate>();
        var seedIds = seeds.Select(s => s.Id).ToHashSet();
        using var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(seeds.Select(async seed =>
        {
            await gate.WaitAsync(ct);
            try { return (seed, (await InnerTube.RelatedAsync(seed.Id, null, ct)).Items); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("For you: related failed: " + ex.Message); return (seed, new List<VideoItem>()); }
            finally { gate.Release(); }
        }));

        foreach (var (seed, related) in results)
        {
            for (var rank = 0; rank < related.Count; rank++)
            {
                var v = related[rank];
                if (seedIds.Contains(v.Id) || v.IsShort) continue;
                if (!candidates.TryGetValue(v.Id, out var c)) candidates[v.Id] = c = new Candidate(v);
                c.Score += seed.Weight / (1 + rank * 0.12);
                c.Seeds++;
            }
        }

        // ---- rank ----
        foreach (var c in candidates.Values)
        {
            var ch = c.Item.ChannelId;
            if (c.Seeds > 1) c.Score *= 1 + 0.35 * (c.Seeds - 1);                 // several of your videos lead here
            if (!string.IsNullOrEmpty(ch))
            {
                c.Score += 0.25 * Math.Log(1 + channelAffinity.GetValueOrDefault(ch));
                if (subscribed.Contains(ch)) c.Score *= 1.3;
            }
            if (LocalLibrary.IsWatched(c.Item.Id)) c.Score = 0;                    // already watched (here or on YouTube)
            else if (LocalLibrary.GetProgress(c.Item.Id) > 0) c.Score *= 0.5;      // started before
            if (prefs.NotInterested.Contains(c.Item.Id) || (ch.Length > 0 && prefs.BlockedChannels.Contains(ch))) c.Score = 0;
        }

        var ranked = candidates.Values.Where(c => c.Score > 0).OrderByDescending(c => c.Score).ToList();

        // ---- variety: no more than a few videos per channel, spread out ----
        var perChannel = new Dictionary<string, int>();
        var feed = new List<VideoItem>();
        var overflow = new List<VideoItem>();
        foreach (var c in ranked)
        {
            var ch = c.Item.ChannelId.Length > 0 ? c.Item.ChannelId : c.Item.ChannelTitle;
            var n = perChannel.GetValueOrDefault(ch);
            if (n >= PerChannelCap) { overflow.Add(c.Item); continue; }
            if (feed.Count >= 2 && feed[^1].ChannelTitle == c.Item.ChannelTitle && feed[^2].ChannelTitle == c.Item.ChannelTitle)
            { overflow.Add(c.Item); continue; }
            perChannel[ch] = n + 1;
            feed.Add(c.Item);
        }

        // ---- sprinkle in fresh uploads from the subscribed channels you actually watch ----
        if (DataApi.Available && subscribed.Count > 0)
        {
            try
            {
                var subs = await DataApi.SubscriptionsAsync(ct);
                var uploads = await FeedService.GetFeedAsync(subs, ct);
                var fresh = uploads
                    .Where(v => v.Published > DateTimeOffset.Now.AddDays(-3) && !v.IsLive && !LocalLibrary.IsWatched(v.Id) && LocalLibrary.GetProgress(v.Id) == 0)
                    .Where(v => !prefs.NotInterested.Contains(v.Id) && !prefs.BlockedChannels.Contains(v.ChannelId))
                    .Where(v => channelAffinity.ContainsKey(v.ChannelId) && feed.All(f => f.Id != v.Id))
                    .OrderByDescending(v => channelAffinity[v.ChannelId])
                    .Take(12).ToList();
                for (var i = 0; i < fresh.Count; i++)
                    feed.Insert(Math.Min(feed.Count, 2 + i * 5), fresh[i]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("For you: fresh uploads failed: " + ex.Message); }
        }

        feed.AddRange(overflow.Take(40));
        if (feed.Count == 0) return feed;   // nothing came back (offline?): try again next time
        _cache = feed;
        _cachedAt = DateTime.UtcNow;
        return feed;
    }
}
