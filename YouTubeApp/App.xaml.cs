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
        await AuthService.Instance.RefreshAccountAsync(); // name + avatar, validates the token
    }
}
