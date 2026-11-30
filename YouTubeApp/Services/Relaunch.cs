using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;

namespace YouTubeApp.Services;

/// <summary>
/// FluentTube launched again while it's already running: from the Start menu, a notification, a link in another app.
/// Windows tells the running copy from the moment it registers, well before it has a window, so whatever comes in
/// until then waits here instead of getting lost.
/// </summary>
public static class Relaunch
{
    /// <param name="Route">The page a notification is about.</param>
    /// <param name="CommandLine">What FluentTube was launched with.</param>
    public sealed record Request(string? Route, string? CommandLine);

    static readonly object Gate = new();
    static readonly Queue<Request> Waiting = new();
    static Action<Request>? _handler;

    /// <summary>Comes in on any thread.</summary>
    public static void Receive(AppActivationArguments e)
    {
        var request = new Request(null, null);
        try
        {
            request = e.Data switch
            {
                AppNotificationActivatedEventArgs n when n.Arguments.TryGetValue("route", out var route) => new(route, null),
                ILaunchActivatedEventArgs l => new(null, l.Arguments),
                _ => request,
            };
        }
        catch (Exception ex) { Settings.Log("Launched again: " + ex.Message); }   // still comes to the front
        lock (Gate)
        {
            if (_handler == null) Waiting.Enqueue(request);
            else _handler(request);
        }
    }

    /// <summary>The window is ready: what came in so far, in order, and everything after it.</summary>
    public static void Start(Action<Request> handler)
    {
        lock (Gate)
        {
            _handler = handler;
            while (Waiting.TryDequeue(out var request)) handler(request);
        }
    }
}
