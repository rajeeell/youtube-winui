using Microsoft.UI.Xaml;
using YouTubeApp.Services;

namespace YouTubeApp;

public partial class App : Application
{
    public static MainWindow MainWindow { get; internal set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Settings.Log("Unhandled: " + e.Exception);
            e.Handled = true;
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Settings.Load();
        LocalLibrary.Load();
        await AuthService.Instance.TryRestoreAsync();   // local only: keeps you signed in
        var window = new MainWindow();   // the constructor registers itself as App.MainWindow
        // started by Windows at sign-in ("Start with Windows"): wait quietly in the tray
#if TESTHOOKS
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-6000, 0));
        window.AppWindow.Show(false);   // never in front of what the user is doing
        TestHooks.Start(window.DispatcherQueue);
#else
        if (StartupService.LaunchedInBackground) window.StartHidden();
        else window.Activate();
#endif
        NotificationService.Start(MainWindow.DispatcherQueue);
        if (NotificationService.LaunchRoute() is { } route) { MainWindow.OpenTab(route); MainWindow.BringToFront(); } // started from a notification
        if (LinkService.LinkIn(Environment.GetCommandLineArgs()) is { } first) MainWindow.OpenLink(first); // started by a link
        // launched again while running (or while starting): bring this window forward, with a notification's video or a link
        var dispatcher = MainWindow.DispatcherQueue;
        Relaunch.Start(request => dispatcher.TryEnqueue(() =>
        {
            if (request.Route is { } page) MainWindow.OpenTab(page);
            else if (request.CommandLine?.Contains(StartupService.BackgroundArg, StringComparison.OrdinalIgnoreCase) == true)
                return; // a second sign-in start while already running: stay where it is
            else if (LinkService.LinkIn(request.CommandLine) is { } link)
            {
                MainWindow.OpenLink(link);
                return;
            }
            MainWindow.BringToFront();
        }));
        await Task.Run(LinkService.Maintain);
        MainWindow.OfferLinks();
        await AuthService.Instance.RefreshAccountAsync(); // name + avatar, validates the token
        if (Settings.Current.AutoUpdate && await UpdateService.CheckAndDownloadAsync() is { } version) MainWindow.ShowUpdateReady(version);
    }
}
