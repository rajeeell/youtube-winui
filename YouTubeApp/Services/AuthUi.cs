using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace YouTubeApp.Services;

/// <summary>Dialogs for first-time setup and sign-in.</summary>
public static class AuthUi
{
    static bool _busy;

    public static async Task<bool> RequireSignInAsync(XamlRoot root, string reason)
    {
        if (AuthService.Instance.IsSignedIn) return true;
        if (_busy) return false;
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = "Sign in required",
            Content = $"Sign in with your Google account to {reason}.",
            PrimaryButtonText = "Sign in",
            CloseButtonText = "Not now",
            DefaultButton = ContentDialogButton.Primary,
        };
        _busy = true;
        ContentDialogResult r;
        try { r = await dlg.ShowAsync(); } finally { _busy = false; }
        return r == ContentDialogResult.Primary && await SignInAsync(root);
    }

    public static async Task<bool> SignInAsync(XamlRoot root)
    {
        if (_busy) return false;
        if (!AuthService.Instance.HasClientConfig && !await ShowSetupAsync(root)) return false;
        if (AuthService.Instance.IsSignedIn) return true;   // the saved sign-in came back with the credentials
        return await InBrowserAsync(root, AuthService.Instance.SignInAsync,
            "Your web browser opened Google's sign-in page. Choose your account and allow access, then come back here.\n\n" +
            "Google only allows sign-in in a real browser. The browser is used once; after that this app keeps you signed in.");
    }

    /// <summary>Asks Google for permission to read and post comments, keeping the current sign-in if that's cancelled.</summary>
    public static async Task<bool> AllowCommentsAsync(XamlRoot root)
    {
        var auth = AuthService.Instance;
        if (_busy) return false;
        if (!auth.IsSignedIn) return await SignInAsync(root) && auth.CanComment;
        if (auth.CanComment) return true;
        var ok = await InBrowserAsync(root, auth.AllowCommentsAsync,
            "Your web browser opened Google's permission page. Choose the same account and allow FluentTube to manage your " +
            "comments, then come back here. Until you do, you stay signed in as before.");
        if (ok && !auth.CanComment)
            await new ContentDialog
            {
                XamlRoot = root,
                Title = "Comments still aren't allowed",
                Content = new TextBlock
                {
                    Text = "Google didn't give FluentTube permission for comments. It's one of the boxes on Google's permission page: tick it next time.",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "OK",
            }.ShowAsync();
        return ok && auth.CanComment;
    }

    /// <summary>Waits for something Google does in the browser, with a dialog that can cancel it.</summary>
    static async Task<bool> InBrowserAsync(XamlRoot root, Func<CancellationToken, Task> inBrowser, string explanation)
    {
        _busy = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var waiting = new ContentDialog
            {
                XamlRoot = root,
                Title = "Sign in with Google",
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = explanation },
                CloseButtonText = "Cancel",
            };
            var dialogTask = waiting.ShowAsync().AsTask();
            var signIn = inBrowser(cts.Token);
            var first = await Task.WhenAny(dialogTask, signIn);
            if (first == dialogTask)
            {
                cts.Cancel();
                try { await signIn; } catch { }
                return false;
            }
            waiting.Hide();
            try
            {
                await signIn;
                App.MainWindow.BringToFront();
                return true;
            }
            catch (Exception ex)
            {
                App.MainWindow.BringToFront();
                await new ContentDialog
                {
                    XamlRoot = root,
                    Title = "Sign-in failed",
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "OK",
                }.ShowAsync();
                return false;
            }
        }
        finally { _busy = false; }
    }

    public static async Task<bool> ShowSetupAsync(XamlRoot root)
    {
        var auth = AuthService.Instance;
        var id = new TextBox { Header = "Client ID", Text = auth.ClientId ?? "", PlaceholderText = "1234567890-abc...apps.googleusercontent.com" };
        var secret = new PasswordBox { Header = "Client secret", Password = auth.ClientSecret ?? "" };

        var steps = new RichTextBlock { TextWrapping = TextWrapping.Wrap };
        var p = new Paragraph();
        void Line(string s) => p.Inlines.Add(new Run { Text = s + "\n" });
        Line("To sign in, this app needs your own (free) Google API credentials. One-time setup, about 3 minutes:");
        Line("");
        Line("1.  Open Google Cloud Console and create a project.");
        Line("2.  APIs & Services → Library → enable \"YouTube Data API v3\".");
        Line("3.  Google Auth Platform → Branding: give the app a name and your email.");
        Line("4.  Audience: choose External, then click \"Publish app\" (otherwise Google signs you out every 7 days).");
        Line("5.  Clients → Create client → Application type: Desktop app.");
        Line("6.  Paste the Client ID and Client secret below.");
        Line("");
        Line("When you sign in, Google will warn that the app is unverified. That's expected for a personal app: click Advanced → Go to (app name).");
        var link = new Hyperlink { NavigateUri = new Uri("https://console.cloud.google.com/apis/credentials") };
        link.Inlines.Add(new Run { Text = "Open Google Cloud Console" });
        p.Inlines.Add(link);
        steps.Blocks.Add(p);

        var panel = new StackPanel { Spacing = 12, MinWidth = 460 };
        panel.Children.Add(steps);
        panel.Children.Add(id);
        panel.Children.Add(secret);

        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = "Set up Google sign-in",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        _busy = true;
        ContentDialogResult r;
        try { r = await dlg.ShowAsync(); } finally { _busy = false; }
        if (r != ContentDialogResult.Primary) return false;
        if (string.IsNullOrWhiteSpace(id.Text) || string.IsNullOrWhiteSpace(secret.Password)) return false;

        // a different client can't use the old sign-in; a new secret for the same client can
        var clientChanged = auth.ClientId != null && id.Text.Trim() != auth.ClientId;
        if (clientChanged && auth.IsSignedIn) await auth.SignOutAsync();
        auth.SetClient(id.Text.Trim(), secret.Password.Trim());
        if (!auth.IsSignedIn) await auth.TryRestoreAsync();   // saved sign-in still valid: no browser needed
        if (auth.IsSignedIn) _ = auth.RefreshAccountAsync();
        return true;
    }
}
