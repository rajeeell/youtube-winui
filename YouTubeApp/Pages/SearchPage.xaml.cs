using Microsoft.UI.Xaml.Controls;
using YoutubeExplode.Search;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class SearchPage : TabPage
{
    public SearchPage()
    {
        InitializeComponent();
        SetupCards(Results);
    }

    protected override Task LoadAsync(CancellationToken ct)
    {
        var query = Arg;
        SetTitle($"{query} - Search", Glyph(""));

        IAsyncEnumerable<ISearchResult> source =
            VideosTab.IsSelected ? Yt.Client.Search.GetVideosAsync(query, ct)
            : ChannelsTab.IsSelected ? Yt.Client.Search.GetChannelsAsync(query, ct)
            : PlaylistsTab.IsSelected ? Yt.Client.Search.GetPlaylistsAsync(query, ct)
            : Yt.Client.Search.GetResultsAsync(query, ct);

        Bind(Results, IncrementalCollection.FromAsyncEnumerable(source, Yt.FromSearch, 20, ct, DataApi.EnrichAsync),
            $"No results for \"{query}\".");
        return Task.CompletedTask;
    }

    void Filters_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) Reload();
    }
}
