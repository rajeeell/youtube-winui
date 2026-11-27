using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class LibraryPage : TabPage
{
    public LibraryPage()
    {
        InitializeComponent();
        SetupCards(Items, adaptiveGrid: true);
        AuthService.Instance.StateChanged += OnAuthChanged;
    }

    void OnAuthChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);
    protected override void Cleanup() => AuthService.Instance.StateChanged -= OnAuthChanged;

    protected override Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Library", Glyph(""));
        Items.ItemsSource = null;
        ShowEmpty(null);
        var signedIn = DataApi.Available;
        SignedOutPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        Sections.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!signedIn) return Task.CompletedTask;

        if (PlaylistsTab.IsSelected) Bind(Items, DataApi.Paged(DataApi.MyPlaylistsAsync, ct), "You don't have any playlists.");
        else Bind(Items, DataApi.Paged(DataApi.LikedAsync, ct), "You haven't liked any videos yet.");
        return Task.CompletedTask;
    }

    void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) Reload();
    }

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.SignInAsync(XamlRoot);
}
