using System.Text.Json;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

public sealed class LocalVideo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string ChannelTitle { get; set; } = "";
    public double Duration { get; set; }
    public double Position { get; set; }
    public DateTimeOffset When { get; set; }
    /// <summary>Came from a Google Takeout import: watched on YouTube, but how far isn't known.</summary>
    public bool Imported { get; set; }

    public VideoItem ToItem() => new()
    {
        Id = Id,
        Title = Title,
        ChannelId = ChannelId,
        ChannelTitle = ChannelTitle,
        Thumbnail = VideoItem.ThumbFor(Id),
        Duration = Duration > 0 ? Fmt.Duration(TimeSpan.FromSeconds(Duration)) : "",
        Meta = Fmt.Ago(When),
    };
}

/// <summary>
/// Watch history and Watch Later kept on this PC (the YouTube API doesn't expose either).
/// Also powers "resume where you left off" and the red progress bars under thumbnails.
/// </summary>
public static class LocalLibrary
{
    const int MaxHistory = 10000;
    static readonly string HistoryPath = Path.Combine(Settings.DataDir, "history.json");
    static readonly string LaterPath = Path.Combine(Settings.DataDir, "watch-later.json");

    static readonly string PrefsPath = Path.Combine(Settings.DataDir, "recommendation-prefs.json");

    public sealed class RecommendationPrefs
    {
        public HashSet<string> NotInterested { get; set; } = new();
        public HashSet<string> BlockedChannels { get; set; } = new();
    }

    public static RecommendationPrefs Prefs { get; private set; } = new();

    public static void MarkNotInterested(string videoId)
    {
        Prefs.NotInterested.Add(videoId);
        SavePrefs();
    }

    public static void BlockChannel(string channelId)
    {
        if (string.IsNullOrEmpty(channelId)) return;
        Prefs.BlockedChannels.Add(channelId);
        SavePrefs();
    }

    public static void ResetPrefs()
    {
        Prefs = new();
        SavePrefs();
    }

    static void SavePrefs()
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            File.WriteAllText(PrefsPath, JsonSerializer.Serialize(Prefs));
        }
        catch { }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    static List<LocalVideo> _history = new();
    static List<LocalVideo> _later = new();
    static Dictionary<string, LocalVideo> _byId = new();
    static DateTime _lastSave;

    public static event EventHandler? Changed;

    public static void Load()
    {
        _history = Read(HistoryPath);
        _later = Read(LaterPath);
        _byId = _history.GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.First());
        try { Prefs = File.Exists(PrefsPath) ? JsonSerializer.Deserialize<RecommendationPrefs>(File.ReadAllText(PrefsPath)) ?? new() : new(); }
        catch (Exception ex) { Prefs = new(); Settings.KeepDamaged(PrefsPath, ex); }
    }

    static List<LocalVideo> Read(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<LocalVideo>>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception ex) { Settings.KeepDamaged(path, ex); return new(); }
    }

    static void Write(string path, List<LocalVideo> list)
    {
        try
        {
            Directory.CreateDirectory(Settings.DataDir);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(list));
            File.Move(path + ".tmp", path, true);
        }
        catch { }
    }

    // ---------- history ----------

    public static IReadOnlyList<LocalVideo> History => _history;

    public static void Record(string id, string title, string channelId, string channelTitle, double position, double duration, bool forceSave = false)
    {
        if (Settings.Current.PauseHistory || string.IsNullOrEmpty(id)) return;
        if (!_byId.TryGetValue(id, out var e))
        {
            e = new LocalVideo { Id = id };
            _byId[id] = e;
        }
        else _history.Remove(e);
        e.Title = title;
        e.ChannelId = channelId;
        e.ChannelTitle = channelTitle;
        if (duration > 0) e.Duration = duration;
        e.Position = position;
        e.When = DateTimeOffset.Now;
        e.Imported = false;   // watched here now, so real progress is known
        _history.Insert(0, e);
        if (_history.Count > MaxHistory)
        {
            foreach (var old in _history.Skip(MaxHistory)) _byId.Remove(old.Id);
            _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
        }
        if (forceSave || DateTime.UtcNow - _lastSave > TimeSpan.FromSeconds(20)) SaveHistory();
    }

    public static void SaveHistory()
    {
        _lastSave = DateTime.UtcNow;
        Write(HistoryPath, _history);
    }

    public static double GetProgress(string id)
    {
        if (!_byId.TryGetValue(id, out var e) || e.Duration <= 0) return 0;
        var p = e.Position / e.Duration;
        return p > 0.95 ? 1 : Math.Clamp(p, 0, 1);
    }

    /// <summary>Where to resume, like YouTube: only for longer videos you didn't finish.</summary>
    public static TimeSpan? ResumePoint(string id)
    {
        if (!_byId.TryGetValue(id, out var e)) return null;
        if (e.Duration < 120 || e.Position < 15 || e.Position > e.Duration - 20) return null;
        return TimeSpan.FromSeconds(e.Position);
    }

    /// <summary>Watched before, either here (more than half) or on YouTube (Takeout import).</summary>
    public static bool IsWatched(string id) =>
        _byId.TryGetValue(id, out var e) && (e.Imported || (e.Duration > 0 && e.Position / e.Duration > 0.5));

    /// <summary>Merges an imported YouTube watch history (newest first). Entries watched in FluentTube win.</summary>
    public static int ImportHistory(IEnumerable<LocalVideo> imported)
    {
        var added = 0;
        foreach (var v in imported)
        {
            if (string.IsNullOrEmpty(v.Id)) continue;
            if (_byId.TryGetValue(v.Id, out var existing))
            {
                if (existing.Imported && v.When > existing.When) existing.When = v.When;
                continue;
            }
            v.Imported = true;
            _byId[v.Id] = v;
            _history.Add(v);
            added++;
        }
        _history = _history.OrderByDescending(h => h.When).ToList();
        if (_history.Count > MaxHistory)
        {
            foreach (var old in _history.Skip(MaxHistory)) _byId.Remove(old.Id);
            _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
        }
        SaveHistory();
        Changed?.Invoke(null, EventArgs.Empty);
        return added;
    }

    /// <summary>Adds imported Watch Later videos (in the order given) that aren't already in the list.</summary>
    public static int ImportWatchLater(IEnumerable<LocalVideo> videos)
    {
        var have = _later.Select(v => v.Id).ToHashSet();
        var add = videos.Where(v => !string.IsNullOrEmpty(v.Id) && have.Add(v.Id)).ToList();
        _later.AddRange(add);
        Write(LaterPath, _later);
        Changed?.Invoke(null, EventArgs.Empty);
        return add.Count;
    }

    public static void RemoveFromHistory(string id)
    {
        if (_byId.Remove(id, out var e)) _history.Remove(e);
        SaveHistory();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ClearHistory()
    {
        _history.Clear();
        _byId.Clear();
        SaveHistory();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    // ---------- watch later ----------

    public static IReadOnlyList<LocalVideo> WatchLater => _later;
    public static bool IsInWatchLater(string id) => _later.Any(v => v.Id == id);

    public static void AddToWatchLater(VideoItem v)
    {
        if (IsInWatchLater(v.Id)) return;
        _later.Insert(0, new LocalVideo
        {
            Id = v.Id, Title = v.Title, ChannelId = v.ChannelId, ChannelTitle = v.ChannelTitle,
            Duration = ParseDuration(v.Duration), When = DateTimeOffset.Now,
        });
        Write(LaterPath, _later);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void RemoveFromWatchLater(string id)
    {
        _later.RemoveAll(v => v.Id == id);
        Write(LaterPath, _later);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void ClearWatchLater()
    {
        _later.Clear();
        Write(LaterPath, _later);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    static double ParseDuration(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        double total = 0;
        foreach (var part in s.Split(':')) total = total * 60 + (double.TryParse(part, out var n) ? n : 0);
        return total;
    }
}
