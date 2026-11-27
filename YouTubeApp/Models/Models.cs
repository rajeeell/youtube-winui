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

    public Visibility DurationVisibility => string.IsNullOrEmpty(Duration) && !IsLive ? Visibility.Collapsed : Visibility.Visible;
    public string Badge => IsLive ? "LIVE" : Duration;
    public Visibility MetaVisibility => string.IsNullOrEmpty(Meta) ? Visibility.Collapsed : Visibility.Visible;
    public string ChannelAndMeta => string.IsNullOrEmpty(Meta) ? ChannelTitle : $"{ChannelTitle}  •  {Meta}";

    public override string Route => Routes.Watch(Id);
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

public sealed class CommentItem
{
    public string Author { get; init; } = "";
    public Uri? Avatar { get; init; }
    public string Text { get; init; } = "";
    public string Meta { get; init; } = "";
}

public sealed class AccountInfo
{
    public string Name { get; init; } = "";
    public string? ChannelId { get; init; }
    public Uri? Avatar { get; init; }
}
