using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// Reads the "Up next" / related videos list from YouTube's own watch-page data endpoint
/// (the same data youtube.com uses; no sign-in or API quota). Not covered by YoutubeExplode.
/// </summary>
public static partial class InnerTube
{
    const string ClientVersion = "2.20251120.01.00";

    static JsonObject Context() => new()
    {
        ["client"] = new JsonObject
        {
            ["clientName"] = "WEB",
            ["clientVersion"] = ClientVersion,
            ["hl"] = "en",
            ["gl"] = System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName,
        },
    };

    static async Task<JsonNode?> PostAsync(string endpoint, JsonObject body, CancellationToken ct)
    {
        body["context"] = Context();
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Yt.Http.PostAsync($"https://www.youtube.com/youtubei/v1/{endpoint}?prettyPrint=false", content, ct);
        res.EnsureSuccessStatusCode();
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
    }

    public sealed record WatchNext(List<VideoItem> Related, string? RelatedContinuation, string? CommentsToken, bool CommentsOff, string? LiveChatToken);

    /// <summary>Everything the watch page needs from YouTube's "next" data in one request.</summary>
    public static async Task<WatchNext> WatchNextAsync(string videoId, CancellationToken ct)
    {
        var root = await PostAsync("next", new JsonObject { ["videoId"] = videoId }, ct);
        var (related, next) = ParseRelated(root, videoId, false);

        string? comments = null;
        if (root?["engagementPanels"] is JsonArray panels)
            foreach (var p in panels)
                if ((string?)p?["engagementPanelSectionListRenderer"]?["panelIdentifier"] == "engagement-panel-comments-section")
                    comments = FindAll(p, "continuationCommand").Select(c => AsString(c?["token"])).FirstOrDefault(t => t != null);
        // only the comments section's own token: the page also holds tokens for related videos
        comments ??= FindAll(root?["contents"], "itemSectionRenderer")
            .Where(s => s is JsonObject && (string?)s["sectionIdentifier"] == "comment-item-section")
            .SelectMany(s => FindAll(s, "continuationCommand"))
            .Select(c => AsString(c?["token"])).FirstOrDefault(t => t != null);
        var commentsOff = comments == null && FindAll(root?["contents"], "messageRenderer")
            .Any(m => m?.ToJsonString().Contains("Comments are turned off", StringComparison.OrdinalIgnoreCase) == true);

        var chat = FindAll(root?["contents"]?["twoColumnWatchNextResults"]?["conversationBar"], "reloadContinuationData")
            .Select(r => AsString(r?["continuation"])).FirstOrDefault(t => t != null);
        return new WatchNext(related, next, comments, commentsOff, chat);
    }

    /// <summary>Related videos for a video, plus a token to fetch more.</summary>
    public static async Task<(List<VideoItem> Items, string? Continuation)> RelatedAsync(string videoId, string? continuation, CancellationToken ct)
    {
        var body = new JsonObject();
        if (continuation != null) body["continuation"] = continuation;
        else body["videoId"] = videoId;
        var root = await PostAsync("next", body, ct);
        return ParseRelated(root, videoId, continuation != null);
    }

    static (List<VideoItem> Items, string? Continuation) ParseRelated(JsonNode? root, string videoId, bool isContinuation)
    {
        JsonArray? results = !isContinuation
            ? root?["contents"]?["twoColumnWatchNextResults"]?["secondaryResults"]?["secondaryResults"]?["results"] as JsonArray
            : FindAll(root, "continuationItems").OfType<JsonArray>().FirstOrDefault();

        var items = new List<VideoItem>();
        string? next = null;
        if (results == null) return (items, null);
        foreach (var r in results)
        {
            if (r?["lockupViewModel"] is JsonObject lockup && ParseLockup(lockup) is { } v && v.Id != videoId) items.Add(v);
            else if (r?["itemSectionRenderer"]?["contents"] is JsonArray inner)
            {
                foreach (var i in inner)
                    if (i?["lockupViewModel"] is JsonObject l2 && ParseLockup(l2) is { } v2 && v2.Id != videoId) items.Add(v2);
                next ??= FindAll(r, "token").Select(AsString).FirstOrDefault();
            }
            else if (r?["continuationItemRenderer"] is JsonNode cont)
                next = FindAll(cont, "token").Select(AsString).FirstOrDefault();
        }
        return (items, next);
    }

    static VideoItem? ParseLockup(JsonObject l)
    {
        if ((string?)l["contentType"] != "LOCKUP_CONTENT_TYPE_VIDEO") return null;
        var id = (string?)l["contentId"];
        if (string.IsNullOrEmpty(id)) return null;
        var meta = l["metadata"]?["lockupMetadataViewModel"];
        var title = (string?)meta?["title"]?["content"] ?? "";
        var rows = (meta?["metadata"]?["contentMetadataViewModel"]?["metadataRows"] as JsonArray)?
            .Select(row => string.Join("  •  ", (row?["metadataParts"] as JsonArray ?? new JsonArray())
                .Select(p => (string?)p?["text"]?["content"]).Where(s => !string.IsNullOrWhiteSpace(s))))
            .ToList() ?? new();
        var badge = FindAll(l["contentImage"], "thumbnailBadgeViewModel")
            .Select(b => (string?)b?["text"]).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
        var channelId = FindAll(meta, "browseId").Select(AsString)
            .FirstOrDefault(s => s != null && s.StartsWith("UC")) ?? "";
        var isLive = badge.Equals("LIVE", StringComparison.OrdinalIgnoreCase);
        return new VideoItem
        {
            Id = id,
            Title = title,
            ChannelId = channelId,
            ChannelTitle = rows.ElementAtOrDefault(0) ?? "",
            Meta = rows.ElementAtOrDefault(1) ?? "",
            Duration = isLive ? "" : badge,
            IsLive = isLive,
            Thumbnail = VideoItem.ThumbFor(id),
        };
    }

    static string? AsString(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static IEnumerable<JsonNode?> FindAll(JsonNode? node, string key)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    if (k == key) yield return v;
                    foreach (var x in FindAll(v, key)) yield return x;
                }
                break;
            case JsonArray a:
                foreach (var v in a)
                    foreach (var x in FindAll(v, key)) yield return x;
                break;
        }
    }
}
