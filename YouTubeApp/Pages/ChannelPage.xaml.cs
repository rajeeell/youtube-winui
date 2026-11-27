using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using YoutubeExplode.Channels;
using YouTubeApp.Services;

namespace YouTubeApp.Pages;

public sealed partial class ChannelPage : TabPage
{
    string _channelId = "";
    string? _subscriptionId;

    public ChannelPage()
    {
        InitializeComponent();
        SetupCards(Videos, adaptiveGrid: true);
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var arg = Arg;
        SetTitle("Channel", Glyph(""));
        Videos.ItemsSource = null;
        SetLoading(true);

        Channel ch = arg switch
        {
            _ when arg.StartsWith('@') => await Yt.Client.Channels.GetByHandleAsync(arg[1..], ct),
            _ when arg.StartsWith("user:") => await Yt.Client.Channels.GetByUserAsync(arg[5..], ct),
            _ when arg.StartsWith("c:") => await Yt.Client.Channels.GetBySlugAsync(arg[2..], ct),
            _ => await Yt.Client.Channels.GetAsync(arg, ct),
        };
        _channelId = ch.Id.Value;

        var avatar = Yt.BestThumb(ch.Thumbnails, 176);
        NameText.Text = ch.Title;
        Avatar.DisplayName = ch.Title;
        Avatar.ProfilePicture = avatar != null ? new BitmapImage(avatar) { DecodePixelWidth = 88 } : null;
        SetTitle(ch.Title, ImageIcon(avatar));
        SubText.Text = "";

        var uploads = "UU" + _channelId[2..];
        var items = DataApi.Available
            ? DataApi.Paged((t, c) => DataApi.PlaylistItemsAsync(uploads, t, c), ct)
            : IncrementalCollection.FromAsyncEnumerable(Yt.Client.Channels.GetUploadsAsync(_channelId, ct), Yt.FromPlaylistVideo, 30, ct);
        Bind(Videos, items, "This channel has no videos.");

        UpdateSubscribeButton();
        if (DataApi.Available)
        {
            var count = await DataApi.SubscriberCountAsync(_channelId, ct);
            SubText.Text = count is { } n ? $"{Fmt.Count(n)} subscribers" : "";
            _subscriptionId = await DataApi.SubscriptionIdAsync(_channelId, ct);
            UpdateSubscribeButton();
        }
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
