using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YouTubeApp.Services;

/// <summary>
/// Imports a Google Takeout export of YouTube (takeout.google.com): watch history (HTML or JSON) and the
/// Watch Later playlist (CSV). YouTube doesn't let other apps read either, so this is how they get in.
/// </summary>
public static partial class TakeoutImporter
{
    public sealed record Result(int HistoryFound, int HistoryAdded, int WatchLaterFound, int WatchLaterAdded, List<string> Notes);

    public static async Task<Result> ImportAsync(string path, CancellationToken ct)
    {
        var notes = new List<string>();
        var files = ReadFiles(path);

        // ---- watch history ----
        var history = new List<LocalVideo>();
        if (files.FirstOrDefault(f => f.Name.EndsWith("watch-history.json", StringComparison.OrdinalIgnoreCase)) is { } json)
            history = ParseHistoryJson(json.Text);
        else if (files.FirstOrDefault(f => f.Name.EndsWith("watch-history.html", StringComparison.OrdinalIgnoreCase)) is { } html)
            history = ParseHistoryHtml(html.Text);
        else notes.Add("No watch history in this export.");

        // ---- Watch Later (playlists/Watch later-videos.csv; the name follows your YouTube language) ----
        var laterIds = new List<(string Id, DateTimeOffset Added)>();
        var later = files.FirstOrDefault(f => IsWatchLaterCsv(f.Name));
        if (later != null) laterIds = ParsePlaylistCsv(later.Text);
        else notes.Add("No Watch Later playlist in this export.");

        var laterVideos = await DescribeAsync(laterIds.OrderByDescending(x => x.Added).Select(x => x.Id).ToList(), ct);
        // save only once everything is read: each save refreshes the Library page
        var historyAdded = LocalLibrary.ImportHistory(history);
        var laterAdded = LocalLibrary.ImportWatchLater(laterVideos);

        RecommendationService.Invalidate();
        return new Result(history.Count, historyAdded, laterIds.Count, laterAdded, notes);
    }

    sealed record TakeoutFile(string Name, string Text);

    static List<TakeoutFile> ReadFiles(string path)
    {
        var list = new List<TakeoutFile>();
        static bool Wanted(string n) =>
            n.EndsWith("watch-history.html", StringComparison.OrdinalIgnoreCase) ||
            n.EndsWith("watch-history.json", StringComparison.OrdinalIgnoreCase) ||
            IsWatchLaterCsv(n);

        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries.Where(e => Wanted(e.FullName)))
            {
                using var r = new StreamReader(e.Open());
                list.Add(new TakeoutFile(e.FullName, r.ReadToEnd()));
            }
        }
        else if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(Wanted))
                list.Add(new TakeoutFile(f, File.ReadAllText(f)));
        }
        else if (Wanted(path)) list.Add(new TakeoutFile(path, File.ReadAllText(path)));
        return list;
    }

    static bool IsWatchLaterCsv(string name)
    {
        var file = Path.GetFileName(name.Replace('\\', '/')).ToLowerInvariant();
        return file.EndsWith(".csv") && (file.StartsWith("watch later") || file.StartsWith("watch-later") || file == "wl.csv"
                                         || file.StartsWith("à regarder plus tard") || file.StartsWith("später ansehen")
                                         || file.StartsWith("ver más tarde") || file.StartsWith("बाद में देखें"));
    }

    // ---------- history: JSON ----------

    static List<LocalVideo> ParseHistoryJson(string text)
    {
        var list = new List<LocalVideo>();
        using var doc = JsonDocument.Parse(text);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var url = e.TryGetProperty("titleUrl", out var u) ? u.GetString() : null;
            if (url == null || VideoIdFrom(url) is not { } id) continue;
            if (e.TryGetProperty("details", out var det) && det.ToString().Contains("Google Ads")) continue;   // ads you were shown
            var title = e.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string channel = "", channelId = "";
            if (e.TryGetProperty("subtitles", out var subs) && subs.ValueKind == JsonValueKind.Array && subs.GetArrayLength() > 0)
            {
                channel = subs[0].TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                channelId = subs[0].TryGetProperty("url", out var cu) ? ChannelIdFrom(cu.GetString()) : "";
            }
            var when = e.TryGetProperty("time", out var tm) && DateTimeOffset.TryParse(tm.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var w)
                ? w : DateTimeOffset.MinValue;
            list.Add(new LocalVideo { Id = id, Title = StripWatched(title), ChannelTitle = channel, ChannelId = channelId, When = when });
        }
        return list;
    }

    // ---------- history: HTML (Takeout's default) ----------

    [GeneratedRegex(@"<a href=""https://www\.youtube\.com/watch\?v=([\w-]{11})[^""]*"">(.*?)</a><br>(?:<a href=""https://www\.youtube\.com/channel/(UC[\w-]+)"">(.*?)</a><br>)?\s*([^<]+?)<br>", RegexOptions.Singleline)]
    private static partial Regex HistoryEntry();

    static List<LocalVideo> ParseHistoryHtml(string html)
    {
        var list = new List<LocalVideo>();
        foreach (Match m in HistoryEntry().Matches(html))
        {
            // ads YouTube showed you are logged too ("Watched at 8:41 PM", no channel): leave them out
            var when = ParseTakeoutDate(WebUtility.HtmlDecode(m.Groups[5].Value));
            if (when == DateTimeOffset.MinValue) continue;
            list.Add(new LocalVideo
            {
                Id = m.Groups[1].Value,
                Title = WebUtility.HtmlDecode(m.Groups[2].Value),
                ChannelId = m.Groups[3].Value,
                ChannelTitle = WebUtility.HtmlDecode(m.Groups[4].Value),
                When = when,
            });
        }
        return list;
    }

    /// <summary>"Nov 27, 2026, 7:55:34 PM IST" → date (the timezone abbreviation is dropped).</summary>
    static DateTimeOffset ParseTakeoutDate(string s)
    {
        s = s.Replace(' ', ' ').Replace(' ', ' ').Trim();
        s = Regex.Replace(s, @"\s+[A-Z]{2,5}([+-]\d{1,2}(:\d{2})?)?$", "");   // trailing "IST", "GMT+5:30"…
        foreach (var culture in new[] { CultureInfo.GetCultureInfo("en-US"), CultureInfo.CurrentCulture, CultureInfo.InvariantCulture })
            if (DateTime.TryParse(s, culture, DateTimeStyles.AssumeLocal, out var d)) return new DateTimeOffset(d);
        return DateTimeOffset.MinValue;
    }

    // ---------- Watch Later CSV ----------

    [GeneratedRegex(@"^\s*([\w-]{11})\s*,\s*(.*)$")]
    private static partial Regex CsvRow();

    static List<(string, DateTimeOffset)> ParsePlaylistCsv(string text)
    {
        var rows = new List<(string, DateTimeOffset)>();
        foreach (var line in text.Split('\n'))
        {
            var m = CsvRow().Match(line.TrimEnd('\r'));
            if (!m.Success || m.Groups[1].Value.Equals("Video ID", StringComparison.OrdinalIgnoreCase)) continue;
            DateTimeOffset.TryParse(m.Groups[2].Value.Trim().Trim('"'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var added);
            rows.Add((m.Groups[1].Value, added));
        }
        return rows;
    }

    // ---------- helpers ----------

    static string? VideoIdFrom(string url) => YoutubeExplode.Videos.VideoId.TryParse(url)?.Value;

    static string ChannelIdFrom(string? url) =>
        url != null && Regex.Match(url, @"/channel/(UC[\w-]+)") is { Success: true } m ? m.Groups[1].Value : "";

    static string StripWatched(string title) => title.StartsWith("Watched ") ? title[8..] : title;

    /// <summary>Titles/channels for Watch Later ids (the CSV only has ids).</summary>
    static async Task<List<LocalVideo>> DescribeAsync(List<string> ids, CancellationToken ct)
    {
        var result = ids.Select(id => new LocalVideo { Id = id, When = DateTimeOffset.Now }).ToList();
        try
        {
            if (DataApi.Available)
            {
                var map = await DataApi.VideosAsync(ids, ct);
                foreach (var v in result)
                    if (map.TryGetValue(v.Id, out var d)) { v.Title = d.Title; v.ChannelTitle = d.ChannelTitle; v.ChannelId = d.ChannelId; }
            }
            else
            {
                using var gate = new SemaphoreSlim(6);
                await Task.WhenAll(result.Take(500).Select(async v =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        var info = await Yt.Client.Videos.GetAsync(v.Id, ct);
                        v.Title = info.Title; v.ChannelTitle = info.Author.ChannelTitle; v.ChannelId = info.Author.ChannelId.Value;
                        v.Duration = info.Duration?.TotalSeconds ?? 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { }
                    finally { gate.Release(); }
                }));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // looking up the titles failed: the list itself is still worth keeping
            Settings.Log("Takeout describe: " + ex.Message);
            foreach (var v in result.Where(v => v.Title.Length == 0)) v.Title = "Video " + v.Id;
        }
        // deleted/private videos come back without a title; leave them out
        return result.Where(v => v.Title.Length > 0).ToList();
    }
}
