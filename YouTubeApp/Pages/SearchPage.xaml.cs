using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using YoutubeExplode.Search;
using YouTubeApp.Services;
using SearchFilter = YouTubeApp.Services.SearchFilter;

namespace YouTubeApp.Pages;

public sealed partial class SearchPage : TabPage
{
    readonly SearchFilter _filter = new();

    public SearchPage()
    {
        InitializeComponent();
        SetupCards(Results);
    }

    protected override Task LoadAsync(CancellationToken ct)
    {
        var query = Arg;
        SetTitle($"{query} - Search", Glyph(""));
        _filter.Type = VideosTab.IsSelected ? 1 : ChannelsTab.IsSelected ? 2 : PlaylistsTab.IsSelected ? 3 : 0;
        FilterText.Text = _filter.ActiveCount > 0 ? $"Filters ({_filter.ActiveCount})" : "Filters";

        // youtube.com's own search (has views/dates and supports filters); falls back to YoutubeExplode
        string? token = null;
        var first = true;
        IncrementalCollection? fallback = null;
        var items = new IncrementalCollection(async c =>
        {
            if (fallback != null)
            {
                var more = await fallback.LoadMoreItemsAsync(20);
                var list = fallback.Skip(fallback.Count - (int)more.Count).ToList();
                return (list, fallback.HasMoreItems);
            }
            if (!first && token == null) return ([], false);
            try
            {
                var (page, next) = await InnerTube.SearchAsync(query, _filter, first ? null : token, c);
                first = false;
                token = next;
                return (page, next != null && page.Count > 0);
            }
            catch (Exception ex) when (first && ex is not OperationCanceledException)
            {
                Settings.Log("Search fallback: " + ex.Message);
                first = false;
                IAsyncEnumerable<ISearchResult> source =
                    _filter.Type == 1 ? Yt.Client.Search.GetVideosAsync(query, c)
                    : _filter.Type == 2 ? Yt.Client.Search.GetChannelsAsync(query, c)
                    : _filter.Type == 3 ? Yt.Client.Search.GetPlaylistsAsync(query, c)
                    : Yt.Client.Search.GetResultsAsync(query, c);
                fallback = IncrementalCollection.FromAsyncEnumerable(source, Yt.FromSearch, 20, c, DataApi.EnrichAsync);
                var more = await fallback.LoadMoreItemsAsync(20);
                return (fallback.ToList(), fallback.HasMoreItems);
            }
        }, ct);
        Bind(Results, items, $"No results for \"{query}\".");
        return Task.CompletedTask;
    }

    void Filters_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) Reload();
    }

    /// <summary>YouTube's search filter panel: upload date, duration, features, sort by.</summary>
    void FilterButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();

        MenuFlyoutSubItem Group(string title, string glyph, (string Label, int Value)[] options, Func<int> get, Action<int> set)
        {
            var current = options.FirstOrDefault(o => o.Value == get()).Label;
            var sub = new MenuFlyoutSubItem { Text = $"{title}  ·  {current}", Icon = new FontIcon { Glyph = glyph } };
            foreach (var (label, value) in options)
            {
                var item = new RadioMenuFlyoutItem { Text = label, GroupName = title, IsChecked = get() == value };
                item.Click += (_, _) => { set(value); Reload(); };
                sub.Items.Add(item);
            }
            return sub;
        }

        menu.Items.Add(Group("Upload date", "",
            [("Any time", 0), ("Last hour", 1), ("Today", 2), ("This week", 3), ("This month", 4), ("This year", 5)],
            () => _filter.UploadDate, v => _filter.UploadDate = v));
        menu.Items.Add(Group("Duration", "",
            [("Any", 0), ("Under 4 minutes", 1), ("4 - 20 minutes", 3), ("Over 20 minutes", 2)],
            () => _filter.Duration, v => _filter.Duration = v));
        menu.Items.Add(Group("Sort by", "",
            [("Relevance", 0), ("Upload date", 2), ("View count", 3), ("Rating", 1)],
            () => _filter.Sort, v => _filter.Sort = v));

        var features = new MenuFlyoutSubItem { Text = "Features", Icon = new FontIcon { Glyph = "" } };
        void Feature(string label, Func<bool> get, Action<bool> set)
        {
            var t = new ToggleMenuFlyoutItem { Text = label, IsChecked = get() };
            t.Click += (_, _) => { set(t.IsChecked); Reload(); };
            features.Items.Add(t);
        }
        Feature("Live", () => _filter.Live, v => _filter.Live = v);
        Feature("4K", () => _filter.FourK, v => _filter.FourK = v);
        Feature("HD", () => _filter.Hd, v => _filter.Hd = v);
        Feature("Subtitles/CC", () => _filter.Subtitles, v => _filter.Subtitles = v);
        Feature("Creative Commons", () => _filter.CreativeCommons, v => _filter.CreativeCommons = v);
        menu.Items.Add(features);

        if (_filter.ActiveCount > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = "Clear filters", Icon = new FontIcon { Glyph = "" } };
            clear.Click += (_, _) =>
            {
                _filter.Sort = _filter.UploadDate = _filter.Duration = 0;
                _filter.Live = _filter.FourK = _filter.Hd = _filter.Subtitles = _filter.CreativeCommons = false;
                Reload();
            };
            menu.Items.Add(clear);
        }
        menu.ShowAt(FilterButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }
}
