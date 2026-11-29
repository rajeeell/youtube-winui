using System.Globalization;
using System.Xml;
using Google.Apis.Util;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>Signed-in YouTube features via the official YouTube Data API v3.</summary>
public static class DataApi
{
    static YouTubeService Api => AuthService.Instance.Api ?? throw new InvalidOperationException("Sign in to use this feature.");
    public static bool Available => AuthService.Instance.IsSignedIn;

    static List<ChannelItem>? _subsCache;

    /// <summary>Signing out: the next account must not see this one's subscriptions.</summary>
    public static void ForgetAccount() => _subsCache = null;

    static Uri? Thumb(ThumbnailDetails? t) => Fmt.Url(t?.Medium?.Url ?? t?.High?.Url ?? t?.Default__?.Url);

    static TimeSpan? IsoDuration(string? iso)
    {
        if (string.IsNullOrEmpty(iso) || iso == "P0D") return null;
        try { return XmlConvert.ToTimeSpan(iso); } catch { return null; }
    }

    public static VideoItem ToItem(Video v) => new()
    {
        Id = v.Id,
        Title = v.Snippet?.Title ?? "",
        ChannelId = v.Snippet?.ChannelId ?? "",
        ChannelTitle = v.Snippet?.ChannelTitle ?? "",
        Thumbnail = VideoItem.ThumbFor(v.Id),
        IsLive = v.Snippet?.LiveBroadcastContent == "live",
        Duration = Fmt.Duration(IsoDuration(v.ContentDetails?.Duration)),
        Meta = Fmt.Join(Fmt.Views(v.Statistics?.ViewCount), Fmt.Ago(v.Snippet?.PublishedAtDateTimeOffset)),
    };

    public static async Task<(List<object> Items, string? Next)> TrendingAsync(string? pageToken, CancellationToken ct)
    {
        var req = Api.Videos.List("snippet,contentDetails,statistics");
        req.Chart = VideosResource.ListRequest.ChartEnum.MostPopular;
        try { req.RegionCode = RegionInfo.CurrentRegion.TwoLetterISORegionName; } catch { }
        req.MaxResults = 24;
        req.PageToken = pageToken;
        var res = await req.ExecuteAsync(ct);
        return (res.Items.Select(ToItem).Cast<object>().ToList(), res.NextPageToken);
    }

    public static async Task<(List<object> Items, string? Next)> LikedAsync(string? pageToken, CancellationToken ct)
    {
        var req = Api.Videos.List("snippet,contentDetails,statistics");
        req.MyRating = VideosResource.ListRequest.MyRatingEnum.Like;
        req.MaxResults = 30;
        req.PageToken = pageToken;
        var res = await req.ExecuteAsync(ct);
        return (res.Items.Select(ToItem).Cast<object>().ToList(), res.NextPageToken);
    }

    public static async Task<(List<object> Items, string? Next)> MyPlaylistsAsync(string? pageToken, CancellationToken ct)
    {
        var req = Api.Playlists.List("snippet,contentDetails");
        req.Mine = true;
        req.MaxResults = 50;
        req.PageToken = pageToken;
        var res = await req.ExecuteAsync(ct);
        return (res.Items.Select(p => (object)new PlaylistCardItem
        {
            Id = p.Id,
            Title = p.Snippet?.Title ?? "",
            Thumbnail = Thumb(p.Snippet?.Thumbnails),
            Subtitle = $"{p.ContentDetails?.ItemCount ?? 0} videos",
        }).ToList(), res.NextPageToken);
    }

    public static async Task<(List<object> Items, string? Next)> PlaylistItemsAsync(string playlistId, string? pageToken, CancellationToken ct)
    {
        var req = Api.PlaylistItems.List("snippet,contentDetails");
        req.PlaylistId = playlistId;
        req.MaxResults = 50;
        req.PageToken = pageToken;
        var res = await req.ExecuteAsync(ct);
        var ids = res.Items
            .Where(i => i.ContentDetails?.VideoId != null && i.Snippet?.VideoOwnerChannelId != null)
            .Select(i => i.ContentDetails.VideoId).ToList();
        var details = await VideosAsync(ids, ct);
        var items = ids.Where(details.ContainsKey).Select(id => (object)details[id]).ToList();
        return (items, res.NextPageToken);
    }

    /// <summary>Full video cards (duration, views, date) for up to N ids, 50 per request.</summary>
    public static async Task<Dictionary<string, VideoItem>> VideosAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var map = new Dictionary<string, VideoItem>();
        foreach (var chunk in ids.Distinct().Chunk(50))
        {
            var req = Api.Videos.List("snippet,contentDetails,statistics");
            req.Id = new Repeatable<string>(chunk);
            req.MaxResults = 50;
            var res = await req.ExecuteAsync(ct);
            foreach (var v in res.Items) map[v.Id] = ToItem(v);
        }
        return map;
    }

    /// <summary>Adds view counts / upload dates to cards that came from a source without them.</summary>
    public static async Task EnrichAsync(List<object> items, CancellationToken ct)
    {
        if (!Available) return;
        var videos = items.OfType<VideoItem>().ToList();
        if (videos.Count == 0) return;
        try
        {
            var map = await VideosAsync(videos.Select(v => v.Id).ToList(), ct);
            foreach (var v in videos)
                if (map.TryGetValue(v.Id, out var d))
                {
                    v.Meta = d.Meta;
                    if (string.IsNullOrEmpty(v.Duration)) v.Duration = d.Duration;
                }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Settings.Log("Enrich failed: " + ex.Message); }
    }

    public static async Task<List<ChannelItem>> SubscriptionsAsync(CancellationToken ct, bool force = false)
    {
        if (_subsCache != null && !force) return _subsCache;
        var all = new List<ChannelItem>();
        string? token = null;
        do
        {
            var req = Api.Subscriptions.List("snippet");
            req.Mine = true;
            req.MaxResults = 50;
            req.Order = SubscriptionsResource.ListRequest.OrderEnum.Alphabetical;
            req.PageToken = token;
            var res = await req.ExecuteAsync(ct);
            all.AddRange(res.Items.Select(s => new ChannelItem
            {
                Id = s.Snippet.ResourceId.ChannelId,
                Title = s.Snippet.Title,
                Thumbnail = Thumb(s.Snippet.Thumbnails),
            }));
            token = res.NextPageToken;
        } while (token != null && all.Count < 2000);
        _subsCache = all;
        return all;
    }

    public static async Task<string?> SubscriptionIdAsync(string channelId, CancellationToken ct)
    {
        var req = Api.Subscriptions.List("id");
        req.Mine = true;
        req.ForChannelId = channelId;
        var res = await req.ExecuteAsync(ct);
        return res.Items?.FirstOrDefault()?.Id;
    }

    public static async Task<string> SubscribeAsync(string channelId)
    {
        var sub = new Subscription
        {
            Snippet = new SubscriptionSnippet { ResourceId = new ResourceId { Kind = "youtube#channel", ChannelId = channelId } },
        };
        var res = await Api.Subscriptions.Insert(sub, "snippet").ExecuteAsync();
        _subsCache = null;
        FeedService.Invalidate();
        return res.Id;
    }

    public static async Task UnsubscribeAsync(string subscriptionId)
    {
        await Api.Subscriptions.Delete(subscriptionId).ExecuteAsync();
        _subsCache = null;
        FeedService.Invalidate();
    }

    public static async Task<string> GetRatingAsync(string videoId, CancellationToken ct)
    {
        var res = await Api.Videos.GetRating(videoId).ExecuteAsync(ct);
        return res.Items?.FirstOrDefault()?.Rating ?? "none";
    }

    public static Task RateAsync(string videoId, string rating) => Api.Videos.Rate(videoId, rating switch
    {
        "like" => VideosResource.RateRequest.RatingEnum.Like,
        "dislike" => VideosResource.RateRequest.RatingEnum.Dislike,
        _ => VideosResource.RateRequest.RatingEnum.None,
    }).ExecuteAsync();

    public static async Task<ulong?> SubscriberCountAsync(string channelId, CancellationToken ct)
    {
        var req = Api.Channels.List("statistics");
        req.Id = channelId;
        var res = await req.ExecuteAsync(ct);
        var s = res.Items?.FirstOrDefault()?.Statistics;
        return s?.HiddenSubscriberCount == true ? null : s?.SubscriberCount;
    }

    static CommentItem ToComment(CommentSnippet c, string threadId, long replies, bool isReply) => new()
    {
        Author = c.AuthorDisplayName ?? "",
        AuthorChannelId = c.AuthorChannelId?.Value,
        Avatar = Fmt.Url(c.AuthorProfileImageUrl),
        Text = System.Net.WebUtility.HtmlDecode(c.TextDisplay ?? ""),
        Meta = Fmt.Join(Fmt.Ago(c.PublishedAtDateTimeOffset), c.UpdatedAtDateTimeOffset > c.PublishedAtDateTimeOffset?.AddMinutes(1) ? "(edited)" : null),
        Likes = c.LikeCount > 0 ? Fmt.Count(c.LikeCount ?? 0) : "",
        ThreadId = threadId,
        ReplyCount = replies,
        IsReply = isReply,
    };

    public static async Task<(List<CommentItem> Items, string? Next, bool Disabled)> CommentsAsync(string videoId, string? pageToken, CancellationToken ct, bool newestFirst = false)
    {
        var req = Api.CommentThreads.List("snippet");
        req.VideoId = videoId;
        req.MaxResults = 20;
        req.Order = newestFirst ? CommentThreadsResource.ListRequest.OrderEnum.Time : CommentThreadsResource.ListRequest.OrderEnum.Relevance;
        req.TextFormat = CommentThreadsResource.ListRequest.TextFormatEnum.PlainText;
        req.PageToken = pageToken;
        try
        {
            var res = await req.ExecuteAsync(ct);
            var items = res.Items.Select(t => ToComment(t.Snippet.TopLevelComment.Snippet, t.Id, t.Snippet.TotalReplyCount ?? 0, false)).ToList();
            return (items, res.NextPageToken, false);
        }
        // a 403 can also mean a missing permission or a used-up quota; only this reason means "turned off"
        catch (Google.GoogleApiException ex) when (ex.Error?.Errors?.Any(e => e.Reason == "commentsDisabled") == true)
        {
            return ([], null, true);
        }
    }

    public static async Task<ulong?> CommentCountAsync(string videoId, CancellationToken ct)
    {
        var req = Api.Videos.List("statistics");
        req.Id = videoId;
        var res = await req.ExecuteAsync(ct);
        return res.Items?.FirstOrDefault()?.Statistics?.CommentCount;
    }

    public static async Task<List<CommentItem>> RepliesAsync(string threadId, CancellationToken ct)
    {
        var all = new List<CommentItem>();
        string? token = null;
        do
        {
            var req = Api.Comments.List("snippet");
            req.ParentId = threadId;
            req.MaxResults = 100;
            req.TextFormat = CommentsResource.ListRequest.TextFormatEnum.PlainText;
            req.PageToken = token;
            var res = await req.ExecuteAsync(ct);
            all.AddRange(res.Items.Select(c => ToComment(c.Snippet, threadId, 0, true)));
            token = res.NextPageToken;
        } while (token != null && all.Count < 500);
        all.Reverse(); // API returns newest first; YouTube shows oldest first
        return all;
    }

    public static async Task PostCommentAsync(string videoId, string text)
    {
        var thread = new CommentThread
        {
            Snippet = new CommentThreadSnippet
            {
                VideoId = videoId,
                TopLevelComment = new Comment { Snippet = new CommentSnippet { TextOriginal = text } },
            },
        };
        await Api.CommentThreads.Insert(thread, "snippet").ExecuteAsync();
    }

    public static async Task AddToPlaylistAsync(string playlistId, string videoId)
    {
        var item = new PlaylistItem
        {
            Snippet = new PlaylistItemSnippet
            {
                PlaylistId = playlistId,
                ResourceId = new ResourceId { Kind = "youtube#video", VideoId = videoId },
            },
        };
        await Api.PlaylistItems.Insert(item, "snippet").ExecuteAsync();
    }

    public static async Task<string> CreatePlaylistAsync(string title, string privacy)
    {
        var pl = new Playlist
        {
            Snippet = new PlaylistSnippet { Title = title },
            Status = new PlaylistStatus { PrivacyStatus = privacy },
        };
        var res = await Api.Playlists.Insert(pl, "snippet,status").ExecuteAsync();
        return res.Id;
    }

    public sealed record ChannelDetails(string Description, ulong? Subscribers, ulong? Videos, ulong? Views, Uri? Banner, DateTimeOffset? Joined, string? Country);

    public static async Task<ChannelDetails?> ChannelDetailsAsync(string channelId, CancellationToken ct)
    {
        var req = Api.Channels.List("snippet,statistics,brandingSettings");
        req.Id = channelId;
        var res = await req.ExecuteAsync(ct);
        var c = res.Items?.FirstOrDefault();
        if (c == null) return null;
        var banner = c.BrandingSettings?.Image?.BannerExternalUrl;
        return new ChannelDetails(
            c.Snippet?.Description ?? "",
            c.Statistics?.HiddenSubscriberCount == true ? null : c.Statistics?.SubscriberCount,
            c.Statistics?.VideoCount,
            c.Statistics?.ViewCount,
            banner != null ? Fmt.Url(banner + "=w2120-fcrop64=1,00005a57ffffa5a8-k-c0xffffffff-no-nd-rj") : null,
            c.Snippet?.PublishedAtDateTimeOffset,
            c.Snippet?.Country);
    }

    public static async Task<(List<object> Items, string? Next)> ChannelPlaylistsAsync(string channelId, string? pageToken, CancellationToken ct)
    {
        var req = Api.Playlists.List("snippet,contentDetails");
        req.ChannelId = channelId;
        req.MaxResults = 50;
        req.PageToken = pageToken;
        var res = await req.ExecuteAsync(ct);
        return (res.Items.Select(p => (object)new PlaylistCardItem
        {
            Id = p.Id,
            Title = p.Snippet?.Title ?? "",
            Thumbnail = Thumb(p.Snippet?.Thumbnails),
            Subtitle = $"{p.ContentDetails?.ItemCount ?? 0} videos",
        }).ToList(), res.NextPageToken);
    }

    /// <summary>Data-API paging wrapped as an infinite-scroll collection.</summary>
    public static IncrementalCollection Paged(Func<string?, CancellationToken, Task<(List<object> Items, string? Next)>> page, CancellationToken ct)
    {
        string? token = null;
        var started = false;
        return new IncrementalCollection(async c =>
        {
            if (started && token == null) return ([], false);
            started = true;
            var (items, next) = await page(token, c);
            token = next;
            return (items, next != null);
        }, ct);
    }
}
