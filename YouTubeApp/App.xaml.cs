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
        // launched again while running: bring this window forward (and open a notification's video)
        Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().Activated += (_, e) => MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (e.Data is Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs n && n.Arguments.TryGetValue("route", out var r))
                MainWindow.OpenTab(r);
            else if (e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs l
                     && l.Arguments?.Contains(StartupService.BackgroundArg, StringComparison.OrdinalIgnoreCase) == true)
                return; // a second sign-in start while already running: stay where it is
            else if (e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs open && LinkService.LinkIn(open.Arguments) is { } link)
            {
                MainWindow.OpenLink(link);
                return;
            }
            MainWindow.BringToFront();
        });
        if (NotificationService.LaunchRoute() is { } route) { MainWindow.OpenTab(route); MainWindow.BringToFront(); } // started from a notification
        if (LinkService.LinkIn(Environment.GetCommandLineArgs()) is { } first) MainWindow.OpenLink(first); // started by a link
        await Task.Run(LinkService.Maintain);
        MainWindow.OfferLinks();
        await AuthService.Instance.RefreshAccountAsync(); // name + avatar, validates the token
        if (Settings.Current.AutoUpdate && await UpdateService.CheckAndDownloadAsync() is { } version) MainWindow.ShowUpdateReady(version);
    }
}
