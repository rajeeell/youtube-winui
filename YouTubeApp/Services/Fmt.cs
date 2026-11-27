using System.Globalization;

namespace YouTubeApp.Services;

public static class Fmt
{
    public static string Count(double n)
    {
        static string F(double v) => v < 10 ? v.ToString("0.#", CultureInfo.CurrentCulture) : Math.Floor(v).ToString("0", CultureInfo.CurrentCulture);
        return n switch
        {
            < 1_000 => n.ToString("0", CultureInfo.CurrentCulture),
            < 1_000_000 => F(n / 1_000) + "K",
            < 1_000_000_000 => F(n / 1_000_000) + "M",
            _ => F(n / 1_000_000_000) + "B",
        };
    }

    public static string Views(double? n) => n is null ? "" : n == 1 ? "1 view" : $"{Count(n.Value)} views";

    public static string Ago(DateTimeOffset? when)
    {
        if (when is null) return "";
        var d = DateTimeOffset.UtcNow - when.Value;
        if (d.TotalSeconds < 0) return "Upcoming";
        static string P(int n, string unit) => n == 1 ? $"1 {unit} ago" : $"{n} {unit}s ago";
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return P((int)d.TotalMinutes, "minute");
        if (d.TotalDays < 1) return P((int)d.TotalHours, "hour");
        if (d.TotalDays < 7) return P((int)d.TotalDays, "day");
        if (d.TotalDays < 30) return P((int)(d.TotalDays / 7), "week");
        if (d.TotalDays < 365) return P((int)(d.TotalDays / 30), "month");
        return P((int)(d.TotalDays / 365), "year");
    }

    public static string Join(params string?[] parts) => string.Join("  •  ", parts.Where(p => !string.IsNullOrEmpty(p)));

    public static string Duration(TimeSpan? t)
    {
        if (t is null) return "";
        var v = t.Value;
        return v.TotalHours >= 1 ? $"{(int)v.TotalHours}:{v.Minutes:00}:{v.Seconds:00}" : $"{v.Minutes}:{v.Seconds:00}";
    }

    public static Uri? Url(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("//")) s = "https:" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) ? u : null;
    }
}
