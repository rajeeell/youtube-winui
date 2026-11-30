using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;

namespace YouTubeApp;

/// <summary>
/// Replaces WinUI's generated Main so Velopack (installer, uninstaller and auto-updater) can handle its
/// command-line hooks before any UI starts.
/// </summary>
public static class Program
{
    [DllImport("Microsoft.ui.xaml.dll")]
    static extern void XamlCheckProcessRequirements();

#if TESTHOOKS
    const string InstanceKey = "FluentTube.Test";
#else
    const string InstanceKey = "FluentTube.Main";
#endif

    [STAThread]
    static void Main(string[] args)
    {
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => Services.LinkService.Remove())
            .Run();

        XamlCheckProcessRequirements();
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // One FluentTube at a time: a second launch (Start menu, notification click) hands over to the
        // running window instead. Two copies would overwrite each other's settings on exit.
        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!main.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            Task.Run(() => main.RedirectActivationToAsync(activation).AsTask()).Wait();
            return;
        }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
