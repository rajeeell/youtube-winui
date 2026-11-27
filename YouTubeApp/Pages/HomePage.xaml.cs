using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class HomePage : TabPage
{
    bool _force;

    public HomePage()
    {
        InitializeComponent();
        SetupCards(Feed, adaptiveGrid: true);
        Sections.SelectedItem = Settings.Current.HomeTab switch { 1 => SubsTab, 2 => TrendingTab, _ => ForYouTab };
        AuthService.Instance.StateChanged += OnAuthChanged;
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);

    protected override void Cleanup() => AuthService.Instance.StateChanged -= OnAuthChanged;

    /// <summary>Coming back to Home after watching something: drop what you've now watched, keep your scroll position.</summary>
    protected override void OnResumed()
    {
        base.OnResumed();
        if (ForYouTab.IsSelected) RemoveFromFeed(v => LocalLibrary.IsWatched(v.Id));
    }

    /// <summary>Removes a video from the For you grid right away (after Not interested / Don't recommend channel).</summary>
    public void RemoveFromFeed(Func<Models.VideoItem, bool> match)
    {
        if (Feed.ItemsSource is System.Collections.IList list)
            foreach (var v in list.OfType<Models.VideoItem>().Where(match).ToList()) list.Remove(v);
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Home", Glyph(""));
        Feed.ItemsSource = null;
        StatusText.Visibility = Visibility.Collapsed;
        ShowEmpty(null);

        var signedIn = AuthService.Instance.IsSignedIn;
        var hasHistory = LocalLibrary.History.Count > 0;
        // signed out with no history: nothing personal to show yet, so show the welcome screen
        var welcome = !signedIn && (!hasHistory || !ForYouTab.IsSelected);
        SignedOutPanel.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
        Header.Visibility = signedIn || hasHistory ? Visibility.Visible : Visibility.Collapsed;
        if (welcome) return;

        var force = _force;
        _force = false;

        if (ForYouTab.IsSelected)
        {
            SetLoading(true);
            StatusText.Text = "Picked for you from what you watch" + (signedIn ? " and like" : "") + ". Right-click a video to say Not interested.";
            StatusText.Visibility = Visibility.Visible;
            var picks = await RecommendationService.BuildAsync(ct, force);
            ct.ThrowIfCancellationRequested();
            SetLoading(false);
            var prefs = LocalLibrary.Prefs;
            var visible = picks.Where(v => !LocalLibrary.IsWatched(v.Id)
                                           && !prefs.NotInterested.Contains(v.Id)
                                           && !prefs.BlockedChannels.Contains(v.ChannelId)).Cast<object>().ToList();
            Bind(Feed, IncrementalCollection.FromList(visible, 36, ct),
                "Watch or like a few videos and your recommendations will show up here. " +
                "Or bring in your YouTube history: Library → Import from Google Takeout.");
            return;
        }

        if (TrendingTab.IsSelected)
        {
            Bind(Feed, DataApi.Paged(DataApi.TrendingAsync, ct));
            return;
        }

        SetLoading(true);
        var subs = await DataApi.SubscriptionsAsync(ct, force);
        if (subs.Count == 0)
        {
            SetLoading(false);
            ShowEmpty("You're not subscribed to any channels yet. Subscribe to channels to fill this feed.");
            return;
        }
        StatusText.Text = $"Latest uploads from your {subs.Count} subscriptions";
        StatusText.Visibility = Visibility.Visible;
        var feed = await FeedService.GetFeedAsync(subs, ct, force);
        ct.ThrowIfCancellationRequested();
        SetLoading(false);
        Bind(Feed, IncrementalCollection.FromList(feed.Cast<object>().ToList(), 36, ct), "No recent uploads.");
    }

    void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) Reload();
    }

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.SignInAsync(XamlRoot);

    /// <summary>F5 on the home page refetches the feed instead of using the 10-minute cache.</summary>
    public override void UserReload() { _force = true; Reload(); }
}
