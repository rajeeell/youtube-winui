using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using YoutubeExplode.Channels;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class ChannelPage : TabPage
{
    string _channelId = "";
    string? _subscriptionId;
    DataApi.ChannelDetails? _details;
    bool _headerLoaded;

    public ChannelPage()
    {
        InitializeComponent();
        SetupCards(Videos, adaptiveGrid: true);
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        _headerLoaded = false;
        await LoadHeaderAsync(Arg, ct);
        ShowSection(ct);
    }

    async Task LoadHeaderAsync(string arg, CancellationToken ct)
    {
        SetTitle("Channel", Glyph(""));
        Videos.ItemsSource = null;
        Banner.Visibility = Visibility.Collapsed;
        SetLoading(true);

        Channel ch = arg switch
        {
            _ when arg.StartsWith('@') => await Yt.Client.Channels.GetByHandleAsync(arg[1..], ct),
            _ when arg.StartsWith("user:") => await Yt.Client.Channels.GetByUserAsync(arg[5..], ct),
            _ when arg.StartsWith("c:") => await Yt.Client.Channels.GetBySlugAsync(arg[2..], ct),
            _ => await Yt.Client.Channels.GetAsync(arg, ct),
        };
        _channelId = ch.Id.Value;
        _headerLoaded = true;

        var avatar = Yt.BestThumb(ch.Thumbnails, 240);
        NameText.Text = ch.Title;
        Avatar.DisplayName = ch.Title;
        Avatar.ProfilePicture = avatar != null ? new BitmapImage(avatar) { DecodePixelWidth = 120 } : null;
        SetTitle(ch.Title, ImageIcon(avatar));
        SubText.Text = "";
        ShortDescription.Text = "";
        _details = null;
        _subscriptionId = null;
        UpdateSubscribeButton();

        if (DataApi.Available)
        {
            _details = await DataApi.ChannelDetailsAsync(_channelId, ct);
            if (_details != null)
            {
                SubText.Text = Fmt.Join(arg.StartsWith('@') ? arg : null,
                    _details.Subscribers is { } s ? $"{Fmt.Count(s)} subscribers" : null,
                    _details.Videos is { } v ? $"{Fmt.Count(v)} videos" : null);
                ShortDescription.Text = _details.Description.Split('\n').FirstOrDefault() ?? "";
                if (_details.Banner != null)
                {
                    BannerImage.ImageSource = new BitmapImage(_details.Banner);
                    Banner.Visibility = Visibility.Visible;
                }
            }
            _subscriptionId = await DataApi.SubscriptionIdAsync(_channelId, ct);
            UpdateSubscribeButton();
        }
    }

    void ShowSection(CancellationToken ct)
    {
        Videos.Visibility = AboutTab.IsSelected ? Visibility.Collapsed : Visibility.Visible;
        AboutPanel.Visibility = AboutTab.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        ShowEmpty(null);
        SetLoading(false);

        if (AboutTab.IsSelected)
        {
            AboutStats.Children.Clear();
            if (_details == null)
            {
                AboutDescription.Text = "Sign in to see this channel's description and details.";
                return;
            }
            AboutDescription.Text = string.IsNullOrWhiteSpace(_details.Description) ? "No description." : _details.Description;
            void Stat(string glyph, string text)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
                row.Children.Add(new TextBlock { Text = text });
                AboutStats.Children.Add(row);
            }
            Stat("", $"youtube.com/channel/{_channelId}");
            if (_details.Subscribers is { } s) Stat("", $"{s:N0} subscribers");
            if (_details.Videos is { } v) Stat("", $"{v:N0} videos");
            if (_details.Views is { } views) Stat("", $"{views:N0} views");
            if (_details.Joined is { } j) Stat("", $"Joined {j:MMM d, yyyy}");
            if (!string.IsNullOrEmpty(_details.Country)) Stat("", _details.Country!);
            return;
        }

        if (PlaylistsTab.IsSelected)
        {
            if (!DataApi.Available) { Videos.ItemsSource = null; ShowEmpty("Sign in to see this channel's playlists."); return; }
            Bind(Videos, DataApi.Paged((t, c) => DataApi.ChannelPlaylistsAsync(_channelId, t, c), ct), "This channel has no public playlists.");
            return;
        }

        var uploads = "UU" + _channelId[2..];
        var items = DataApi.Available
            ? DataApi.Paged((t, c) => DataApi.PlaylistItemsAsync(uploads, t, c), ct)
            : IncrementalCollection.FromAsyncEnumerable(Yt.Client.Channels.GetUploadsAsync(_channelId, ct), Yt.FromPlaylistVideo, 30, ct);
        Bind(Videos, items, "This channel has no videos.");
    }

    void Sections_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded && _headerLoaded) ShowSection(Cts.Token);
    }

    void UpdateSubscribeButton()
    {
        var subscribed = _subscriptionId != null;
        SubscribeButton.Content = subscribed ? "Subscribed" : "Subscribe";
        SubscribeButton.Style = (Style)Application.Current.Resources[subscribed ? "DefaultButtonStyle" : "AccentButtonStyle"];
        SubscribeButton.CornerRadius = new CornerRadius(18);
        SubscribeButton.Padding = new Thickness(16, 7, 16, 7);
    }

    async void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        if (_channelId.Length == 0 || !await AuthUi.RequireSignInAsync(XamlRoot, "subscribe to channels")) return;
        SubscribeButton.IsEnabled = false;
        try
        {
            if (_subscriptionId == null) _subscriptionId = await DataApi.SubscribeAsync(_channelId);
            else { await DataApi.UnsubscribeAsync(_subscriptionId); _subscriptionId = null; }
            UpdateSubscribeButton();
        }
        catch (Exception ex) { ReportError(ex); }
        finally { SubscribeButton.IsEnabled = true; }
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyText($"https://www.youtube.com/channel/{_channelId}");
        CopyButton.Content = "Copied!";
        await Task.Delay(1500);
        CopyButton.Content = "Copy link";
    }
}
