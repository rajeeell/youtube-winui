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
        AuthService.Instance.StateChanged += OnAuthChanged;
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);

    protected override void Cleanup() => AuthService.Instance.StateChanged -= OnAuthChanged;

    protected override async Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Home", Glyph(""));
        Feed.ItemsSource = null;
        StatusText.Visibility = Visibility.Collapsed;
        ShowEmpty(null);

        var signedIn = AuthService.Instance.IsSignedIn;
        SignedOutPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        Header.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!signedIn) return;

        if (TrendingTab.IsSelected)
        {
            Bind(Feed, DataApi.Paged(DataApi.TrendingAsync, ct));
            return;
        }

        SetLoading(true);
        var force = _force;
        _force = false;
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
