using System.Globalization;
using System.Text.RegularExpressions;
using YoutubeExplode.Channels;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;

namespace YouTubeApp.Models;

/// <summary>
/// A route is a small string that identifies what a tab is showing, e.g. "watch:dQw4w9WgXcQ@42",
/// "search:lofi", "channel:@somehandle". Routes are what get saved/restored between sessions.
/// </summary>
public static partial class Routes
{
    public const string Home = "home";
    public const string Subscriptions = "subscriptions";
    public const string Library = "library";
    public const string Settings = "settings";

    public static string Watch(string videoId, double seconds = 0, string? list = null)
    {
        var r = "watch:" + videoId;
        if (seconds >= 1) r += "@" + (int)seconds;
        if (!string.IsNullOrEmpty(list)) r += "?list=" + list;
        return r;
    }

    /// <summary>"ID@123?list=PL..." → (ID, 123, PL...)</summary>
    public static (string Id, double Seconds, string? List) ParseWatch(string arg)
    {
        string? list = null;
        var q = arg.IndexOf('?');
        if (q >= 0)
        {
            var query = arg[(q + 1)..];
            arg = arg[..q];
            if (query.StartsWith("list=")) list = query[5..];
        }
        var at = arg.IndexOf('@');
        if (at < 0) return (arg, 0, list);
        return (arg[..at], double.TryParse(arg[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0, list);
    }
    public static string Search(string query) => "search:" + query;
    public static string Shorts(string? videoId = null) => "shorts:" + videoId;
    public static string Channel(string idOrHandle) => "channel:" + idOrHandle;
    public static string Playlist(string id) => "playlist:" + id;

    public static (string Kind, string Arg) Parse(string route)
    {
        var i = route.IndexOf(':');
        return i < 0 ? (route, "") : (route[..i], route[(i + 1)..]);
    }

    public static Type PageFor(string kind) => kind switch
    {
        "watch" => typeof(Pages.WatchPage),
        "search" => typeof(Pages.SearchPage),
        "shorts" => typeof(Pages.ShortsPage),
        "channel" => typeof(Pages.ChannelPage),
        "playlist" => typeof(Pages.PlaylistPage),
        "subscriptions" => typeof(Pages.SubscriptionsPage),
        "library" => typeof(Pages.LibraryPage),
        "settings" => typeof(Pages.SettingsPage),
        _ => typeof(Pages.HomePage),
    };

    /// <summary>Turns whatever the user typed in the search box into a route.</summary>
    public static string FromUserInput(string text)
    {
        text = text.Trim();
        return FromUrl(text) ?? Search(text);
    }

    /// <summary>Recognises YouTube links (videos, shorts, playlists, channels, handles). Returns null otherwise.</summary>
    public static string? FromUrl(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;

        if (text.StartsWith('@') && !text.Contains(' ') && ChannelHandle.TryParse(text) is { } bareHandle)
            return Channel("@" + bareHandle.Value);

        if (!text.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            return null;

        // full links: the same rules as for links from other apps
        if (Services.LinkService.RouteFor(text) is { } route) return route;

        if (text.Contains("/shorts/", StringComparison.OrdinalIgnoreCase) && VideoId.TryParse(text) is { } shortId)
            return Shorts(shortId.Value);
        if (VideoId.TryParse(text) is { } vid)
            return Watch(vid.Value, ParseTimestamp(text), text.Contains("list=") ? PlaylistId.TryParse(text)?.Value : null);
        if (PlaylistId.TryParse(text) is { } pl)
            return Playlist(pl.Value);
        if (ChannelId.TryParse(text) is { } ch)
            return Channel(ch.Value);
        if (ChannelHandle.TryParse(text) is { } handle)
            return Channel("@" + handle.Value);
        if (UserName.TryParse(text) is { } user)
            return Channel("user:" + user.Value);
        if (ChannelSlug.TryParse(text) is { } slug)
            return Channel("c:" + slug.Value);
        return null;
    }

    internal static double ParseTimestamp(string url)
    {
        var m = TimeParam().Match(url);
        if (!m.Success) return 0;
        var v = m.Groups[1].Value;
        if (double.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plain)) return plain;
        double total = 0;
        foreach (Match part in TimePart().Matches(v))
        {
            var n = double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);
            total += part.Groups[2].Value switch { "h" => n * 3600, "m" => n * 60, _ => n };
        }
        return total;
    }


    [GeneratedRegex(@"[?&#]t=([0-9hms]+)")]
    private static partial Regex TimeParam();
    [GeneratedRegex(@"(\d+)([hms])")]
    private static partial Regex TimePart();
}
