using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YouTubeApp.Models;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class SubscriptionsPage : TabPage
{
    List<ChannelItem> _all = new();
    bool _force;

    public SubscriptionsPage()
    {
        InitializeComponent();
        SetupCards(Channels, adaptiveGrid: true, minItemWidth: 200);
        AuthService.Instance.StateChanged += OnAuthChanged;
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);
    protected override void Cleanup() => AuthService.Instance.StateChanged -= OnAuthChanged;

    public override void UserReload() { _force = true; Reload(); }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Subscriptions", Glyph(""));
        Channels.ItemsSource = null;
        ShowEmpty(null);
        var signedIn = DataApi.Available;
        SignedOutPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        HeaderText.Visibility = Filter.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!signedIn) return;

        SetLoading(true);
        var force = _force;
        _force = false;
        _all = await DataApi.SubscriptionsAsync(ct, force);
        SetLoading(false);
        HeaderText.Text = $"Subscriptions ({_all.Count})";
        ApplyFilter();
    }

    void ApplyFilter()
    {
        var q = Filter.Text.Trim();
        var list = q.Length == 0 ? _all : _all.Where(c => c.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        Channels.ItemsSource = list;
        ShowEmpty(list.Count == 0 ? (q.Length == 0 ? "You're not subscribed to any channels yet." : "No matching channels.") : null);
    }

    void Filter_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.SignInAsync(XamlRoot);
}
