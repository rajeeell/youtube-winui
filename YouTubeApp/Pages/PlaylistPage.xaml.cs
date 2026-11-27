using Microsoft.UI.Xaml;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class PlaylistPage : TabPage
{
    IncrementalCollection? _items;

    public PlaylistPage()
    {
        InitializeComponent();
        SetupCards(Videos, adaptiveGrid: true);
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var id = Arg;
        SetTitle("Playlist", Glyph(""));
        NameText.Text = "Playlist";
        SubText.Text = "";

        // every card carries the playlist so it opens with the playlist as its queue
        var index = 0;
        object Tag(object o)
        {
            if (o is VideoItem v) { v.PlaylistId = id; v.PlaylistIndex = index++; }
            return o;
        }
        _items = DataApi.Available
            ? DataApi.Paged(async (t, c) => { var (items, next) = await DataApi.PlaylistItemsAsync(id, t, c); return (items.Select(Tag).ToList(), next); }, ct)
            : IncrementalCollection.FromAsyncEnumerable(Yt.Client.Playlists.GetVideosAsync(id, ct), v => Tag(Yt.FromPlaylistVideo(v)), 30, ct);
        Bind(Videos, _items, "This playlist is empty or private.");

        try
        {
            var pl = await Yt.Client.Playlists.GetAsync(id, ct);
            NameText.Text = pl.Title;
            SubText.Text = Fmt.Join(pl.Author?.ChannelTitle, pl.Count is { } n ? $"{n} videos" : null);
            SetTitle(pl.Title, Glyph(""));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // private playlists can't be read anonymously; the item list (via your account) still works
        }
    }

    void PlayAll_Click(object sender, RoutedEventArgs e)
    {
        WatchPage.SetShuffle(false);
        if (_items?.FirstOrDefault() is VideoItem v) Shell.Navigate(v.Route);
    }

    void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        WatchPage.SetShuffle(true);
        var videos = _items?.OfType<VideoItem>().ToList() ?? [];
        if (videos.Count > 0) Shell.Navigate(videos[Random.Shared.Next(videos.Count)].Route);
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyText($"https://www.youtube.com/playlist?list={Arg}");
        CopyButton.Content = "Copied!";
        await Task.Delay(1500);
        CopyButton.Content = "Copy link";
    }
}
