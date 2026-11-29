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
        AuthService.Instance.StateChanged += OnChanged;
        LocalLibrary.Changed += OnChanged;
    }

    void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Reload);

    protected override void Cleanup()
    {
        AuthService.Instance.StateChanged -= OnChanged;
        LocalLibrary.Changed -= OnChanged;
    }

    // local lists change while you watch; refresh when coming back
    protected override void OnResumed()
    {
        base.OnResumed();
        if (HistoryTab.IsSelected || LaterTab.IsSelected) Reload();
    }

    protected override Task LoadAsync(CancellationToken ct)
    {
        SetTitle("Library", Glyph(""));
        Items.ItemsSource = null;
        ShowEmpty(null);
        SetLoading(false);
        var local = HistoryTab.IsSelected || LaterTab.IsSelected;
        HistoryTools.Visibility = HistoryTab.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        LocalNote.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        PauseHistoryButton.IsChecked = Settings.Current.PauseHistory;

        if (HistoryTab.IsSelected)
        {
            var q = HistorySearch.Text.Trim();
            var list = LocalLibrary.History
                .Where(h => q.Length == 0 || h.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) || h.ChannelTitle.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                .Select(h => (object)h.ToItem()).ToList();
            Items.ItemsSource = list;
            ShowEmpty(list.Count == 0 ? (q.Length > 0 ? "No matches in your history." : "Videos you watch will show up here.") : null);
            SignedOutPanel.Visibility = Visibility.Collapsed;
            return Task.CompletedTask;
        }
        if (LaterTab.IsSelected)
        {
            var list = LocalLibrary.WatchLater.Select(h => (object)h.ToItem()).ToList();
            Items.ItemsSource = list;
            ShowEmpty(list.Count == 0 ? "Save videos to watch later: right-click any video → Save to Watch later." : null);
            SignedOutPanel.Visibility = Visibility.Collapsed;
            return Task.CompletedTask;
        }

        var signedIn = DataApi.Available;
        SignedOutPanel.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        if (!signedIn) return Task.CompletedTask;
        if (PlaylistsTab.IsSelected) Bind(Items, DataApi.Paged(DataApi.MyPlaylistsAsync, ct), "You don't have any playlists.");
        else Bind(Items, DataApi.Paged(DataApi.LikedAsync, ct), "You haven't liked any videos yet.");
        return Task.CompletedTask;
    }

    void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) Reload();
    }

    void HistorySearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Reload();

    async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Clear watch history?",
            Content = "This removes your watch history and resume positions from this PC. It can't be undone.",
            PrimaryButtonText = "Clear",
            CloseButtonText = "Cancel",
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary) LocalLibrary.ClearHistory();
    }

    void PauseHistory_Click(object sender, RoutedEventArgs e)
    {
        Settings.Current.PauseHistory = PauseHistoryButton.IsChecked == true;
        Settings.Save();
    }

    async void SignIn_Click(object sender, RoutedEventArgs e) => await AuthUi.SignInAsync(XamlRoot);

    const string TakeoutYouTubeUrl = "https://takeout.google.com/settings/takeout/custom/youtube";

    async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!await ShowTakeoutGuideAsync()) return;
        await PickAndImportAsync();
    }

#if TESTHOOKS
    public Task<TakeoutImporter.Result> TestImportAsync(string path) => TakeoutImporter.ImportAsync(path, CancellationToken.None);
#endif

    /// <summary>Starts the Takeout import (used by Settings → Import from Google Takeout).</summary>
    public void StartImport()
    {
        if (IsLoaded && XamlRoot != null) { Import_Click(this, new RoutedEventArgs()); return; }
        void OnLoaded(object s, RoutedEventArgs e) { Loaded -= OnLoaded; Import_Click(this, e); }
        Loaded += OnLoaded;
    }

    /// <summary>How to get the export from Google, with a button straight to Takeout (YouTube pre-selected).</summary>
    async Task<bool> ShowTakeoutGuideAsync()
    {
        var steps = new StackPanel { Spacing = 10, MaxWidth = 520 };
        steps.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "YouTube doesn't let other apps read your watch history or Watch Later, but Google lets you download " +
                   "them yourself. Get the file once, and FluentTube imports it.",
        });
        string[] lines =
        [
            "1.  Click \"Open Google Takeout\" below. YouTube is already selected.",
            "2.  Click \"All YouTube data included\", tick only history and playlists, then OK. (Skips your uploaded videos, so the file stays small.)",
            "3.  Click \"Next step\", then \"Create export\". Google emails you a download link, usually within minutes.",
            "4.  Download the .zip from that email, come back here and click \"I have the file\".",
        ];
        foreach (var l in lines) steps.Children.Add(new TextBlock { Text = l, TextWrapping = TextWrapping.Wrap });
        steps.Children.Add(new TextBlock
        {
            Text = "You get: your recent watch history (resume points and \"watched\" marks), your whole Watch Later list, " +
                   "and much better For you recommendations. You can re-import a newer export any time.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["SecondaryText"],
        });

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Bring in your YouTube history and Watch Later",
            Content = new ScrollViewer { Content = steps, MaxHeight = 480 },
            PrimaryButtonText = "I have the file",
            SecondaryButtonText = "Open Google Takeout",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        // opening Takeout keeps this guide open so the steps stay in view
        dlg.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await Windows.System.Launcher.LaunchUriAsync(new Uri(TakeoutYouTubeUrl));
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    async Task PickAndImportAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads,
            ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
        };
        foreach (var ext in new[] { ".zip", ".html", ".json", ".csv" }) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        ImportButton.IsEnabled = false;
        SetLoading(true);
        try
        {
            // not the page's own token: the import changes the library, which reloads this page and would cancel it
            var r = await TakeoutImporter.ImportAsync(file.Path, CancellationToken.None);
            var lines = new List<string>
            {
                $"Watch history: {r.HistoryAdded:N0} new of {r.HistoryFound:N0} videos",
                $"Watch Later: {r.WatchLaterAdded:N0} new of {r.WatchLaterFound:N0} videos",
            };
            lines.AddRange(r.Notes);
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Imported from Google Takeout",
                Content = new TextBlock { Text = string.Join("\n", lines) + "\n\nFor you on the Home page now learns from this history.", TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "OK",
            }.ShowAsync();
        }
        catch (Exception ex)
        {
            ReportError(new Exception("Couldn't read that export: " + ex.Message));
        }
        finally
        {
            ImportButton.IsEnabled = true;
            SetLoading(false);
            Reload();
        }
    }
}
