using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>Search filters, encoded the way youtube.com encodes them (a small protobuf in the "params" field).</summary>
public sealed class SearchFilter
{
    public int Sort;        // 0 relevance, 1 rating, 2 upload date, 3 view count
    public int UploadDate;  // 0 any, 1 last hour, 2 today, 3 this week, 4 this month, 5 this year
    public int Type;        // 0 any, 1 video, 2 channel, 3 playlist
    public int Duration;    // 0 any, 1 under 4 min, 3 4-20 min, 2 over 20 min
    public bool Live, FourK, Hd, Subtitles, CreativeCommons;

    public bool IsDefault => Sort == 0 && UploadDate == 0 && Type == 0 && Duration == 0 && !Live && !FourK && !Hd && !Subtitles && !CreativeCommons;
    public int ActiveCount => (Sort != 0 ? 1 : 0) + (UploadDate != 0 ? 1 : 0) + (Duration != 0 ? 1 : 0)
                              + (Live ? 1 : 0) + (FourK ? 1 : 0) + (Hd ? 1 : 0) + (Subtitles ? 1 : 0) + (CreativeCommons ? 1 : 0);

    public string? ToParams()
    {
        if (IsDefault) return null;
        var filters = new List<byte>();
        void Field(List<byte> buf, int field, int value)
        {
            if (value == 0) return;
            buf.Add((byte)(field << 3));
            buf.Add((byte)value);
        }
        Field(filters, 1, UploadDate);
        Field(filters, 2, Type);
        Field(filters, 3, Duration);
        if (Hd) Field(filters, 4, 1);
        if (Subtitles) Field(filters, 5, 1);
        if (CreativeCommons) Field(filters, 6, 1);
        if (Live) Field(filters, 8, 1);
        if (FourK) Field(filters, 14, 1);

        var root = new List<byte>();
        Field(root, 1, Sort);
        if (filters.Count > 0)
        {
            root.Add(2 << 3 | 2);
            root.Add((byte)filters.Count);
            root.AddRange(filters);
        }
        return Convert.ToBase64String(root.ToArray());
    }
}

public sealed record Storyboard(string UrlTemplate, int Level, int Width, int Height, int Count, int Columns, int Rows, int IntervalMs, string Name, string Sigh)
{
    public int PerSheet => Columns * Rows;

    /// <summary>Which sheet image and which cell in it shows the frame at this time.</summary>
    public (Uri Sheet, int Col, int Row) FrameAt(TimeSpan t, TimeSpan duration)
    {
        var interval = IntervalMs > 0 ? IntervalMs : Math.Max(1, duration.TotalMilliseconds / Math.Max(1, Count));
        var index = Math.Clamp((int)(t.TotalMilliseconds / interval), 0, Count - 1);
        var sheet = index / PerSheet;
        var cell = index % PerSheet;
        var url = UrlTemplate.Replace("$L", Level.ToString()).Replace("$N", Name.Replace("$M", sheet.ToString()));
        if (!string.IsNullOrEmpty(Sigh)) url += "&sigh=" + Sigh;
        return (new Uri(url), cell % Columns, cell / Columns);
    }
}

public static partial class InnerTube
{
    // ================= search =================

    public static async Task<(List<object> Items, string? Continuation)> SearchAsync(string query, SearchFilter? filter, string? continuation, CancellationToken ct)
    {
        var body = new JsonObject();
        if (continuation != null) body["continuation"] = continuation;
        else
        {
            body["query"] = query;
            if (filter?.ToParams() is { } p) body["params"] = p;
        }
        var root = await PostAsync("search", body, ct);
        var scope = continuation == null ? root?["contents"] : root?["onResponseReceivedCommands"];
        var items = new List<object>();
        var seen = new HashSet<string>();
        CollectSearchItems(scope, items, seen);
        var next = FindAll(scope, "continuationCommand").Select(c => AsString(c?["token"])).LastOrDefault(t => t != null);
        return (items, next);
    }

    static void CollectSearchItems(JsonNode? node, List<object> items, HashSet<string> seen)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["adSlotRenderer"] != null || o["promotedSparklesWebRenderer"] != null) return; // skip ads
                if (o["videoRenderer"] is JsonObject vr) { Add(ParseVideoRenderer(vr)); return; }
                if (o["channelRenderer"] is JsonObject cr) { Add(ParseChannelRenderer(cr)); return; }
                if (o["shortsLockupViewModel"] is JsonObject sl) { Add(ParseShortsLockup(sl)); return; }
                if (o["lockupViewModel"] is JsonObject lv) { Add(ParsePlaylistLockup(lv) ?? (object?)ParseLockup(lv)); return; }
                foreach (var (_, v) in o) CollectSearchItems(v, items, seen);
                break;
            case JsonArray a:
                foreach (var v in a) CollectSearchItems(v, items, seen);
                break;
        }

        void Add(object? item)
        {
            if (item is CardItem c && seen.Add(c.GetType().Name + c.Id)) items.Add(item);
        }
    }

    static string Text(JsonNode? n) =>
        (string?)n?["simpleText"] ?? (string?)n?["content"] ?? string.Concat((n?["runs"] as JsonArray ?? new JsonArray()).Select(r => (string?)r?["text"]));

    static VideoItem? ParseVideoRenderer(JsonObject v)
    {
        var id = (string?)v["videoId"];
        if (id == null) return null;
        var isLive = FindAll(v["badges"], "style").Select(AsString).Any(s => s == "BADGE_STYLE_TYPE_LIVE_NOW")
                     || FindAll(v["thumbnailOverlays"], "style").Select(AsString).Any(s => s == "LIVE");
        var views = Text(v["shortViewCountText"]);
        if (views.Length == 0) views = Text(v["viewCountText"]);
        return new VideoItem
        {
            Id = id,
            Title = Text(v["title"]),
            ChannelTitle = Text(v["ownerText"]),
            ChannelId = FindAll(v["ownerText"], "browseId").Select(AsString).FirstOrDefault() ?? "",
            Duration = isLive ? "" : Text(v["lengthText"]),
            IsLive = isLive,
            Meta = Fmt.Join(views, Text(v["publishedTimeText"])),
            Thumbnail = VideoItem.ThumbFor(id),
        };
    }

    static ChannelItem? ParseChannelRenderer(JsonObject c)
    {
        var id = (string?)c["channelId"];
        if (id == null) return null;
        var thumbs = c["thumbnail"]?["thumbnails"] as JsonArray;
        return new ChannelItem
        {
            Id = id,
            Title = Text(c["title"]),
            Thumbnail = Fmt.Url((string?)thumbs?.LastOrDefault()?["url"]),
            Subtitle = Fmt.Join(Text(c["subscriberCountText"]), Text(c["videoCountText"])),
        };
    }

    static VideoItem? ParseShortsLockup(JsonObject s)
    {
        var id = FindAll(s["onTap"], "reelWatchEndpoint").Select(r => AsString(r?["videoId"])).FirstOrDefault(x => x != null);
        if (id == null) return null;
        return new VideoItem
        {
            Id = id,
            Title = Text(s["overlayMetadata"]?["primaryText"]),
            Meta = Text(s["overlayMetadata"]?["secondaryText"]),
            Duration = "SHORTS",
            IsShort = true,
            Thumbnail = VideoItem.ThumbFor(id),
        };
    }

    static PlaylistCardItem? ParsePlaylistLockup(JsonObject l)
    {
        var type = (string?)l["contentType"];
        if (type is not ("LOCKUP_CONTENT_TYPE_PLAYLIST" or "LOCKUP_CONTENT_TYPE_PODCAST")) return null;
        var id = (string?)l["contentId"];
        if (id == null) return null;
        var meta = l["metadata"]?["lockupMetadataViewModel"];
        var rows = FindAll(meta?["metadata"], "metadataParts").OfType<JsonArray>()
            .Select(parts => string.Join("  •  ", parts.Select(p => (string?)p?["text"]?["content"]).Where(t => !string.IsNullOrWhiteSpace(t))))
            .Where(r => r.Length > 0).ToList();
        var thumb = FindAll(l["contentImage"], "sources").OfType<JsonArray>().Select(a => (string?)a.LastOrDefault()?["url"]).FirstOrDefault();
        var count = FindAll(l["contentImage"], "thumbnailBadgeViewModel").Select(b => AsString(b?["text"])).FirstOrDefault(t => t != null);
        return new PlaylistCardItem
        {
            Id = id,
            Title = (string?)meta?["title"]?["content"] ?? "",
            Thumbnail = Fmt.Url(thumb),
            Subtitle = Fmt.Join(rows.FirstOrDefault(), count),
        };
    }

    // ================= seek bar previews =================

    static readonly Dictionary<string, Storyboard?> StoryboardCache = new();

    /// <summary>Thumbnail sprite sheets used for the preview above the seek bar (from the watch page).</summary>
    public static async Task<Storyboard?> StoryboardAsync(string videoId, CancellationToken ct)
    {
        if (StoryboardCache.TryGetValue(videoId, out var cached)) return cached;
        var html = await Yt.Http.GetStringAsync($"https://www.youtube.com/watch?v={videoId}&hl=en", ct);
        var m = Regex.Match(html, "\"playerStoryboardSpecRenderer\":\\{\"spec\":\"([^\"]+)\"");
        Storyboard? sb = null;
        if (m.Success)
        {
            var spec = Regex.Unescape(m.Groups[1].Value);
            var parts = spec.Split('|');
            if (parts.Length >= 2)
            {
                var level = parts.Length - 2;            // highest-resolution level
                var f = parts[^1].Split('#');
                if (f.Length >= 8)
                {
                    sb = new Storyboard(parts[0], level, int.Parse(f[0]), int.Parse(f[1]), int.Parse(f[2]), int.Parse(f[3]),
                        int.Parse(f[4]), int.Parse(f[5]), f[6], f[7]);
                }
            }
        }
        if (sb is { } s && (s.Count <= 0 || s.Columns <= 0 || s.Rows <= 0 || s.Width <= 0)) sb = null;
        StoryboardCache[videoId] = sb;
        return sb;
    }

    // ================= comments (no sign-in needed) =================

    public static async Task<(List<CommentItem> Items, string? Continuation)> CommentsAsync(string continuation, CancellationToken ct)
    {
        var root = await PostAsync("next", new JsonObject { ["continuation"] = continuation }, ct);

        var payloads = new Dictionary<string, JsonNode>();
        foreach (var m in FindAll(root?["frameworkUpdates"], "mutations").OfType<JsonArray>().SelectMany(a => a))
            if (m?["payload"]?["commentEntityPayload"] is JsonNode p && (string?)m["entityKey"] is { } key)
                payloads[key] = p;

        var items = new List<CommentItem>();
        string? next = null;
        var lists = FindAll(root?["onResponseReceivedEndpoints"], "continuationItems").OfType<JsonArray>();
        foreach (var list in lists)
        {
            foreach (var item in list)
            {
                if (item?["commentThreadRenderer"] is JsonObject thread)
                {
                    var vm = thread["commentViewModel"]?["commentViewModel"];
                    if (ToComment(vm, payloads, false) is { } c)
                    {
                        c.RepliesToken = FindAll(thread["replies"], "continuationCommand").Select(x => AsString(x?["token"])).FirstOrDefault(t => t != null);
                        items.Add(c);
                    }
                }
                else if (item?["commentViewModel"] is JsonObject reply)
                {
                    if (ToComment(reply, payloads, true) is { } c) items.Add(c);
                }
                else if (item?["continuationItemRenderer"] is JsonNode cont)
                {
                    next = FindAll(cont, "continuationCommand").Select(x => AsString(x?["token"])).FirstOrDefault(t => t != null) ?? next;
                }
            }
        }
        return (items, next);
    }

    static CommentItem? ToComment(JsonNode? vm, Dictionary<string, JsonNode> payloads, bool isReply)
    {
        var key = (string?)vm?["commentKey"];
        if (key == null || !payloads.TryGetValue(key, out var p)) return null;
        var props = p["properties"];
        var author = p["author"];
        var toolbar = p["toolbar"];
        var likes = (string?)toolbar?["likeCountNotliked"] ?? "";
        var replies = long.TryParse(((string?)toolbar?["replyCount"])?.Replace(",", ""), out var r) ? r : 0;
        var name = (string?)author?["displayName"] ?? "";
        var flags = new List<string>();
        if ((string?)vm?["pinnedText"] is { Length: > 0 } pinned) flags.Add("📌 " + pinned);
        return new CommentItem
        {
            Author = (bool?)author?["isCreator"] == true ? name + "  ✓" : name,
            AuthorChannelId = (string?)author?["channelId"],
            Avatar = Fmt.Url((string?)author?["avatarThumbnailUrl"]),
            Text = (string?)props?["content"]?["content"] ?? "",
            Meta = Fmt.Join(flags.FirstOrDefault(), (string?)props?["publishedTime"]),
            Likes = likes == "0" ? "" : likes,
            ReplyCount = isReply ? 0 : replies,
            IsReply = isReply,
        };
    }

    public static async Task<List<CommentItem>> RepliesAsync(string token, CancellationToken ct)
    {
        var all = new List<CommentItem>();
        string? next = token;
        for (var page = 0; next != null && page < 20; page++)
        {
            var (items, cont) = await CommentsAsync(next, ct);
            all.AddRange(items);
            next = cont;
        }
        return all;
    }

    // ================= live chat =================

    public static async Task<(List<ChatMessage> Messages, string? Continuation, int TimeoutMs)> LiveChatAsync(string continuation, CancellationToken ct)
    {
        var root = await PostAsync("live_chat/get_live_chat", new JsonObject { ["continuation"] = continuation }, ct);
        var live = root?["continuationContents"]?["liveChatContinuation"];
        var messages = new List<ChatMessage>();
        foreach (var action in live?["actions"] as JsonArray ?? new JsonArray())
        {
            var item = action?["addChatItemAction"]?["item"];
            var r = item?["liveChatTextMessageRenderer"] ?? item?["liveChatPaidMessageRenderer"];
            if (r == null) continue;
            var text = new StringBuilder();
            foreach (var run in r["message"]?["runs"] as JsonArray ?? new JsonArray())
            {
                if ((string?)run?["text"] is { } t) text.Append(t);
                else if (run?["emoji"] is JsonNode e)
                {
                    var emojiId = (string?)e["emojiId"] ?? "";
                    text.Append(emojiId.Length <= 4 ? emojiId : ((e["shortcuts"] as JsonArray)?.FirstOrDefault()?.ToString() ?? ""));
                }
            }
            messages.Add(new ChatMessage
            {
                Author = Text(r["authorName"]),
                Avatar = Fmt.Url((string?)(r["authorPhoto"]?["thumbnails"] as JsonArray)?.FirstOrDefault()?["url"]),
                Text = text.ToString(),
                Amount = Text(r["purchaseAmountText"]),
            });
        }
        var cont = (live?["continuations"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var data = cont?.FirstOrDefault().Value;
        var next = (string?)data?["continuation"];
        var timeout = (int?)data?["timeoutMs"] ?? 5000;
        return (messages, next, timeout);
    }

    // ================= shorts =================

    static string SequenceParamsFor(string videoId)
    {
        var bytes = new List<byte> { 0x0a, (byte)videoId.Length };
        bytes.AddRange(Encoding.ASCII.GetBytes(videoId));
        return Convert.ToBase64String(bytes.ToArray());
    }

    /// <summary>A sequence of Shorts that follows the given one (what you get by swiping on youtube.com/shorts).</summary>
    public static async Task<(List<string> Ids, string? Continuation)> ShortsSequenceAsync(string? afterVideoId, string? continuation, CancellationToken ct)
    {
        var p = continuation ?? SequenceParamsFor(afterVideoId!);
        var root = await PostAsync("reel/reel_watch_sequence", new JsonObject { ["sequenceParams"] = p }, ct);
        var ids = new List<string>();
        foreach (var e in root?["entries"] as JsonArray ?? new JsonArray())
        {
            var id = FindAll(e, "reelWatchEndpoint").Select(r => AsString(r?["videoId"])).FirstOrDefault(x => x != null);
            if (id != null && !ids.Contains(id)) ids.Add(id);
        }
        var next = FindAll(root?["continuationEndpoint"], "token").Select(AsString).FirstOrDefault();
        return (ids, next);
    }

    /// <summary>Starting Shorts for the Shorts tab, found the way the Shorts shelf in search finds them.</summary>
    public static async Task<List<string>> ShortsSeedAsync(string query, CancellationToken ct)
    {
        var (items, _) = await SearchAsync(query, null, null, ct);
        return items.OfType<VideoItem>().Where(v => v.IsShort).Select(v => v.Id).ToList();
    }
}
