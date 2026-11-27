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
        new MainWindow().Activate();   // the constructor registers itself as App.MainWindow
        NotificationService.Start(MainWindow.DispatcherQueue);
        // launched again while running: bring this window forward (and open a notification's video)
        Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().Activated += (_, e) => MainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            if (e.Data is Microsoft.Windows.AppNotifications.AppNotificationActivatedEventArgs n && n.Arguments.TryGetValue("route", out var r))
                MainWindow.OpenTab(r);
            MainWindow.BringToFront();
        });
        if (NotificationService.LaunchRoute() is { } route) MainWindow.OpenTab(route); // started from a notification
        await AuthService.Instance.RefreshAccountAsync(); // name + avatar, validates the token
        if (await UpdateService.CheckAndDownloadAsync() is { } version) MainWindow.ShowUpdateReady(version);
    }
}
