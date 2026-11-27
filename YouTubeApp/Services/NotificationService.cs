using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// YouTube's notification bell, rebuilt locally: checks your subscriptions for new uploads every 15 minutes,
/// lists them under the bell, and shows a Windows notification for new ones. (YouTube doesn't let other
/// apps read its own notifications.)
/// </summary>
public static class NotificationService
{
    public static List<VideoItem> Items { get; private set; } = new();
    public static int UnreadCount => Items.Count(v => v.Published > (Settings.Current.NotificationsSeenAt ?? DateTimeOffset.MinValue));
    public static event EventHandler? Changed;

    static DispatcherQueueTimer? _timer;
    static bool _registered, _running;

    public static void Start(DispatcherQueue dq)
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, args) =>
            {
                if (args.Arguments.TryGetValue("route", out var route))
                    dq.TryEnqueue(() => { App.MainWindow.OpenTab(route); App.MainWindow.BringToFront(); });
            };
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex) { Settings.Log("Notifications unavailable: " + ex.Message); }

        _timer = dq.CreateTimer();
        _timer.Interval = TimeSpan.FromMinutes(15);
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        AuthService.Instance.StateChanged += async (_, _) => await RefreshAsync();
        _ = RefreshAsync();
    }

    /// <summary>If the app was started by clicking a notification, the route it should open.</summary>
    public static string? LaunchRoute()
    {
        try
        {
            var args = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (args.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.AppNotification
                && args.Data is AppNotificationActivatedEventArgs n && n.Arguments.TryGetValue("route", out var route))
                return route;
        }
        catch { }
        return null;
    }

    public static void Stop()
    {
        try { if (_registered) AppNotificationManager.Default.Unregister(); } catch { }
    }

    public static void MarkAllSeen()
    {
        Settings.Current.NotificationsSeenAt = DateTimeOffset.Now;
        Settings.Save();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async Task RefreshAsync()
    {
        if (_running) return;
        if (!DataApi.Available) { Items = new(); Changed?.Invoke(null, EventArgs.Empty); return; }
        _running = true;
        try
        {
            var subs = await DataApi.SubscriptionsAsync(CancellationToken.None);
            var feed = await FeedService.GetFeedAsync(subs, CancellationToken.None, force: true);
            var weekAgo = DateTimeOffset.Now.AddDays(-7);
            Items = feed.Where(v => v.Published > weekAgo).Take(50).ToList();

            var newest = Items.Select(v => v.Published ?? DateTimeOffset.MinValue).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            if (Settings.Current.NotifiedUpTo is { } since)
            {
                var fresh = Items.Where(v => v.Published > since).ToList();
                if (Settings.Current.DesktopNotifications && _registered) Toast(fresh);
            }
            if (newest > (Settings.Current.NotifiedUpTo ?? DateTimeOffset.MinValue))
            {
                Settings.Current.NotifiedUpTo = newest; // first run only records the baseline, no toast flood
                Settings.Save();
            }
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex) { Settings.Log("Notification refresh: " + ex.Message); }
        finally { _running = false; }
    }

    static void Toast(List<VideoItem> fresh)
    {
        try
        {
            foreach (var v in fresh.Take(3))
            {
                var n = new AppNotificationBuilder()
                    .AddArgument("route", v.Route)
                    .AddText($"{v.ChannelTitle} uploaded:")
                    .AddText(v.Title)
                    .BuildNotification();
                AppNotificationManager.Default.Show(n);
            }
            if (fresh.Count > 3)
            {
                AppNotificationManager.Default.Show(new AppNotificationBuilder()
                    .AddArgument("route", Routes.Home)
                    .AddText($"{fresh.Count - 3} more new videos from your subscriptions")
                    .BuildNotification());
            }
        }
        catch (Exception ex) { Settings.Log("Toast failed: " + ex.Message); }
    }
}
