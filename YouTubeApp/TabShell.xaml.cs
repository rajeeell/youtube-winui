using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using YouTubeApp.Models;
using YouTubeApp.Pages;
using YouTubeApp.Services;

namespace YouTubeApp;

/// <summary>One browser-style tab: its own toolbar, address/search box and back/forward history.</summary>
public sealed partial class TabShell : UserControl
{
    public TabViewItem TabItem { get; }
    public bool OpenedInBackground { get; set; }
    CancellationTokenSource? _suggestCts;

    public TabShell(TabViewItem item, string route)
    {
        InitializeComponent();
        TabItem = item;
        ContentFrame.Tag = this;
        ContentFrame.Navigated += ContentFrame_Navigated;
        ContentFrame.NavigationFailed += (_, e) => { Settings.Log("Navigation failed: " + e.Exception); e.Handled = true; };
        AuthService.Instance.StateChanged += Auth_StateChanged;
        UpdateAccount();
        Navigate(route);
    }

    public TabPage? CurrentPage => ContentFrame.Content as TabPage;
    public string CurrentRoute => CurrentPage?.Route ?? Routes.Home;

    public void Navigate(string route)
    {
        if (CurrentPage?.Route == route) { CurrentPage.UserReload(); return; }
        var (kind, _) = Routes.Parse(route);
        ContentFrame.Navigate(Routes.PageFor(kind), route);
    }

    public void GoBack() { if (ContentFrame.CanGoBack) ContentFrame.GoBack(); }
    public void GoForward() { if (ContentFrame.CanGoForward) ContentFrame.GoForward(); }
    public void Reload() => CurrentPage?.UserReload();

    public void SetTitle(string title, IconSource? icon = null)
    {
        TabItem.Header = title;
        ToolTipService.SetToolTip(TabItem, title);
        if (icon != null) TabItem.IconSource = icon;
    }

    public void SetChromeVisible(bool visible) => Toolbar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public void FocusSearch() => SearchBox.Focus(FocusState.Keyboard);

    public void Close()
    {
        AuthService.Instance.StateChanged -= Auth_StateChanged;
        _suggestCts?.Cancel();
        CurrentPage?.Close();
        ContentFrame.Content = null;
    }

    void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        BackButton.IsEnabled = ContentFrame.CanGoBack;
        ForwardButton.IsEnabled = ContentFrame.CanGoForward;
        var (kind, arg) = Routes.Parse(e.Parameter as string ?? "");
        SearchBox.Text = kind == "search" ? arg : "";
    }

    // ---------- toolbar ----------

    void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    void Forward_Click(object sender, RoutedEventArgs e) => GoForward();
    void Reload_Click(object sender, RoutedEventArgs e) => Reload();
    void Home_Click(object sender, RoutedEventArgs e) => Navigate(Routes.Home);
    void Subscriptions_Click(object sender, RoutedEventArgs e) => Navigate(Routes.Subscriptions);
    void Library_Click(object sender, RoutedEventArgs e) => Navigate(Routes.Library);

    async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _suggestCts?.Cancel();
        var text = sender.Text.Trim();
        if (text.Length < 2 || Routes.FromUrl(text) != null) { sender.ItemsSource = null; return; }
        var cts = _suggestCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(150, cts.Token);
            var list = await Yt.SuggestAsync(text, cts.Token);
            if (!cts.IsCancellationRequested) sender.ItemsSource = list;
        }
        catch { /* suggestions are optional */ }
    }

    void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (text.Length == 0) return;
        _suggestCts?.Cancel();
        sender.ItemsSource = null;
        var route = Routes.FromUserInput(text);
        if (MainWindow.IsDown(Windows.System.VirtualKey.Control) || MainWindow.IsDown(Windows.System.VirtualKey.Menu))
            App.MainWindow.OpenTab(route, select: true, nextToCurrent: true);
        else
            Navigate(route);
        ContentFrame.Focus(FocusState.Programmatic);
    }

    // ---------- account ----------

    void Auth_StateChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(UpdateAccount);

    void UpdateAccount()
    {
        var acc = AuthService.Instance.Account;
        if (AuthService.Instance.IsSignedIn)
        {
            Avatar.DisplayName = acc?.Name ?? "";
            Avatar.ProfilePicture = acc?.Avatar is { } u ? new BitmapImage(u) { DecodePixelWidth = 28 } : null;
            ToolTipService.SetToolTip(AccountButton, acc?.Name ?? "Signed in");
        }
        else
        {
            Avatar.DisplayName = "";
            Avatar.ProfilePicture = null;
            ToolTipService.SetToolTip(AccountButton, "Sign in");
        }
    }

    void Account_Click(object sender, RoutedEventArgs e)
    {
        var auth = AuthService.Instance;
        var menu = new MenuFlyout();
        if (auth.IsSignedIn)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = auth.Account?.Name ?? "Signed in", IsEnabled = false, Icon = new FontIcon { Glyph = "" } });
            if (auth.Account?.ChannelId is { } cid)
                menu.Items.Add(Item("Your channel", "", () => Navigate(Routes.Channel(cid))));
            menu.Items.Add(Item("Library", "", () => Navigate(Routes.Library)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        else
        {
            menu.Items.Add(Item("Sign in with Google", "", async () => await AuthUi.SignInAsync(XamlRoot)));
        }

        var quality = new MenuFlyoutSubItem { Text = "Default video quality", Icon = new FontIcon { Glyph = "" } };
        foreach (var q in new[] { 2160, 1440, 1080, 720, 480, 360 })
        {
            var r = new RadioMenuFlyoutItem { Text = $"{q}p", GroupName = "q", IsChecked = Settings.Current.PreferredQuality == q };
            r.Click += (_, _) => { Settings.Current.PreferredQuality = q; Settings.Save(); };
            quality.Items.Add(r);
        }
        menu.Items.Add(quality);
        menu.Items.Add(Item("Google API credentials…", "", async () => await AuthUi.ShowSetupAsync(XamlRoot)));

        if (auth.IsSignedIn)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Item("Sign out", "", async () => await auth.SignOutAsync()));
        }
        menu.ShowAt(AccountButton);
    }

    static MenuFlyoutItem Item(string text, string glyph, Action click)
    {
        var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        i.Click += (_, _) => click();
        return i;
    }
}
