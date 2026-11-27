using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace YouTubeApp.Models;

/// <summary>Anything that can be shown as a clickable card and opened in a tab.</summary>
public abstract class CardItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public Uri? Thumbnail { get; init; }
    public abstract string Route { get; }
    public abstract string WebUrl { get; }
}

public sealed class VideoItem : CardItem
{
    public string ChannelId { get; init; } = "";
    public string ChannelTitle { get; init; } = "";
    public string Duration { get; set; } = "";
    public string Meta { get; set; } = "";
    public bool IsLive { get; set; }
    /// <summary>Opens in the vertical Shorts player.</summary>
    public bool IsShort { get; set; }
    public DateTimeOffset? Published { get; set; }
    /// <summary>When set, the video opens with this playlist as its queue.</summary>
    public string? PlaylistId { get; set; }
    public int PlaylistIndex { get; set; }

    public Visibility DurationVisibility => string.IsNullOrEmpty(Duration) && !IsLive ? Visibility.Collapsed : Visibility.Visible;
    public string Badge => IsLive ? "LIVE" : Duration;
    public Visibility MetaVisibility => string.IsNullOrEmpty(Meta) ? Visibility.Collapsed : Visibility.Visible;
    public string ChannelAndMeta => string.IsNullOrEmpty(Meta) ? ChannelTitle : $"{ChannelTitle}  •  {Meta}";
    public string IndexText => (PlaylistIndex + 1).ToString();

    // red "already watched" bar under thumbnails, from local watch history
    public double Progress => Services.LocalLibrary.GetProgress(Id);
    public Visibility ProgressVisibility => Progress > 0.01 ? Visibility.Visible : Visibility.Collapsed;
    public GridLength WatchedStar => new(Math.Max(Progress, 0.0001), GridUnitType.Star);
    public GridLength RemainingStar => new(Math.Max(1 - Progress, 0.0001), GridUnitType.Star);

    public override string Route => IsShort ? Routes.Shorts(Id) : Routes.Watch(Id, 0, PlaylistId);
    public override string WebUrl => $"https://www.youtube.com/watch?v={Id}";

    public static Uri ThumbFor(string videoId) => new($"https://i.ytimg.com/vi/{videoId}/mqdefault.jpg");
}

public sealed class ChannelItem : CardItem
{
    public string Subtitle { get; init; } = "";
    public override string Route => Routes.Channel(Id);
    public override string WebUrl => Id.StartsWith('@') ? $"https://www.youtube.com/{Id}" : $"https://www.youtube.com/channel/{Id}";
}

public sealed class PlaylistCardItem : CardItem
{
    public string Subtitle { get; init; } = "";
    public override string Route => Routes.Playlist(Id);
    public override string WebUrl => $"https://www.youtube.com/playlist?list={Id}";
}

public sealed partial class CommentItem : INotifyPropertyChanged
{
    public string Author { get; init; } = "";
    public string? AuthorChannelId { get; init; }
    public Uri? Avatar { get; init; }
    public string Text { get; init; } = "";
    public string Meta { get; init; } = "";
    public string Likes { get; init; } = "";
    public string ThreadId { get; init; } = "";
    public long ReplyCount { get; init; }
    public bool IsReply { get; init; }
    /// <summary>Set for comments read from youtube.com directly (no sign-in); replies load from this token.</summary>
    public string? RepliesToken { get; set; }

    public ObservableCollection<CommentItem> Replies { get; } = new();
    bool _expanded, _loading;

    public Visibility LikesVisibility => string.IsNullOrEmpty(Likes) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RepliesButtonVisibility => ReplyCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RepliesVisibility => _expanded ? Visibility.Visible : Visibility.Collapsed;
    public string RepliesButtonText => _loading ? "Loading replies…" : _expanded ? "Hide replies" : ReplyCount == 1 ? "1 reply" : $"{ReplyCount} replies";
    public string RepliesGlyph => _expanded ? "" : "";

    public async void ToggleReplies()
    {
        if (_loading) return;
        if (!_expanded && Replies.Count == 0)
        {
            _loading = true;
            Notify();
            try
            {
                var replies = RepliesToken != null
                    ? await Services.InnerTube.RepliesAsync(RepliesToken, CancellationToken.None)
                    : await Services.DataApi.RepliesAsync(ThreadId, CancellationToken.None);
                foreach (var r in replies) Replies.Add(r);
            }
            catch (Exception ex) { Services.Settings.Log("Replies failed: " + ex.Message); }
            _loading = false;
        }
        _expanded = !_expanded && Replies.Count > 0;
        Notify();
    }

    void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RepliesVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RepliesButtonText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RepliesGlyph)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ChatMessage
{
    public string Author { get; init; } = "";
    public Uri? Avatar { get; init; }
    public string Text { get; init; } = "";
    public string Amount { get; init; } = "";
    public Visibility AmountVisibility => string.IsNullOrEmpty(Amount) ? Visibility.Collapsed : Visibility.Visible;
}

public sealed class AccountInfo
{
    public string Name { get; init; } = "";
    public string? ChannelId { get; init; }
    public Uri? Avatar { get; init; }
}
