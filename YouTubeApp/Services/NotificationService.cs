using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// YouTube's notification bell, rebuilt locally: checks your subscriptions for new uploads (every 15 minutes
/// by default), lists them under the bell, and shows a Windows notification for new ones. (YouTube doesn't let
/// other apps read its own notifications.)
/// </summary>
public static class NotificationService
{
    public static List<VideoItem> Items { get; private set; } = new();
    public static int UnreadCount => Items.Count(v => v.Published > (Settings.Current.NotificationsSeenAt ?? DateTimeOffset.MinValue));
    public static event EventHandler? Changed;

    static DispatcherQueueTimer? _timer;
    static bool _registered, _running;

    public static bool IsChecking => _running;
    public static DateTimeOffset? LastChecked { get; private set; }

    public static void Start(DispatcherQueue dq)
    {
#if !TESTHOOKS
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, args) =>
            {
                if (args.Arguments.TryGetValue("route", out var route))
                    dq.TryEnqueue(() => { App.MainWindow.OpenTab(route); App.MainWindow.BringToFront(); });
                else
                    dq.TryEnqueue(App.MainWindow.BringToFront);
            };
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex) { Settings.Log("Notifications unavailable: " + ex.Message); }
#endif

        _timer = dq.CreateTimer();
        ApplyInterval();
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        AuthService.Instance.StateChanged += async (_, _) => await RefreshAsync();
        _ = RefreshAsync();
    }

    /// <summary>Applies Settings.NotificationIntervalMinutes (5 to 120 minutes).</summary>
    public static void ApplyInterval()
    {
        if (_timer != null) _timer.Interval = TimeSpan.FromMinutes(Math.Clamp(Settings.Current.NotificationIntervalMinutes, 5, 120));
    }

    /// <summary>Why Windows won't show FluentTube's notifications, or null when it will.</summary>
    public static string? BlockedReason
    {
        get
        {
            if (!_registered) return "Windows notifications aren't available for FluentTube on this PC.";
            try
            {
                return AppNotificationManager.Default.Setting switch
                {
                    AppNotificationSetting.Enabled => null,
                    AppNotificationSetting.DisabledForUser => "Notifications are turned off for all apps in Windows Settings.",
                    AppNotificationSetting.DisabledForApplication => "Notifications for FluentTube are turned off in Windows Settings.",
                    AppNotificationSetting.DisabledByGroupPolicy => "Notifications are turned off by a policy on this PC.",
                    _ => "Windows is blocking notifications from FluentTube.",
                };
            }
            catch { return null; }
        }
    }

    /// <summary>Shows a sample notification. False if Windows notifications aren't available.</summary>
    public static bool ShowTest()
    {
        if (!_registered) return false;
        try
        {
            AppNotificationManager.Default.Show(Builder()
                .AddArgument("route", Routes.Home)
                .AddText("Notifications are working")
                .AddText("New uploads from channels you subscribe to will show up like this.")
                .BuildNotification());
            return true;
        }
        catch (Exception ex) { Settings.Log("Test toast failed: " + ex.Message); return false; }
    }

    /// <summary>A one-off message (e.g. "still running in the tray"), shown even when upload alerts are off.</summary>
    public static void ShowInfo(string title, string text)
    {
        if (!_registered) return;
        try { AppNotificationManager.Default.Show(Builder().AddText(title).AddText(text).BuildNotification()); }
        catch (Exception ex) { Settings.Log("Info toast failed: " + ex.Message); }
    }

    static AppNotificationBuilder Builder()
    {
        var b = new AppNotificationBuilder();
        if (!Settings.Current.NotificationSound) b.MuteAudio();
        return b;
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

    /// <summary>Tells the bells to redraw (e.g. after the unread-count setting changes).</summary>
    public static void RaiseChanged() => Changed?.Invoke(null, EventArgs.Empty);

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
        Changed?.Invoke(null, EventArgs.Empty);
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
            LastChecked = DateTimeOffset.Now;
        }
        catch (Exception ex) { Settings.Log("Notification refresh: " + ex.Message); }
        finally
        {
            _running = false;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    static void Toast(List<VideoItem> fresh)
    {
        try
        {
            foreach (var v in fresh.Take(3))
            {
                var n = Builder()
                    .AddArgument("route", v.Route)
                    .AddText($"{v.ChannelTitle} uploaded:")
                    .AddText(v.Title)
                    .BuildNotification();
                AppNotificationManager.Default.Show(n);
            }
            if (fresh.Count > 3)
            {
                AppNotificationManager.Default.Show(Builder()
                    .AddArgument("route", Routes.Home)
                    .AddText($"{fresh.Count - 3} more new videos from your subscriptions")
                    .BuildNotification());
            }
        }
        catch (Exception ex) { Settings.Log("Toast failed: " + ex.Message); }
    }
}
