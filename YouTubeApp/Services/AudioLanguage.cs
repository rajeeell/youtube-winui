using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace YouTubeApp.Services;

/// <summary>
/// Which audio language a video plays in. Dubbed videos carry 20+ languages (most of them AI dubs) and YouTube
/// lists them alphabetically, so the choice must never come down to list order.
/// </summary>
public static partial class AudioLanguage
{
    public const string Original = "original";

    /// <summary>YouTube's kind of track: original, dubbed, dubbed-auto, descriptive… (null: not marked).</summary>
    public static string? Kind(string url)
    {
        var m = XtagsParam().Match(url);
        if (!m.Success) return null;
        foreach (var part in Uri.UnescapeDataString(m.Groups[1].Value).Split(':'))
            if (part.StartsWith("acont=", StringComparison.Ordinal)) return part[6..];
        return null;
    }

    [GeneratedRegex(@"[?&]xtags=([^&]*)")]
    private static partial Regex XtagsParam();

    /// <summary>"pt-BR" → "pt", with the old codes YouTube still uses (iw, in) made current.</summary>
    public static string Base(string? code) => (code ?? "").Split('-')[0].ToLowerInvariant() switch { "iw" => "he", "in" => "id", var c => c };

    /// <summary>Lowest plays. Your preferred language first (a real track before an AI dub), then the original.</summary>
    public static int Rank(string? code, string? name, string? kind, bool? isDefault, string preferred)
    {
        var original = IsOriginal(name, kind);
        if (preferred != Original && kind != "descriptive" && Base(code) == Base(preferred))
            return original ? 0 : kind == "dubbed-auto" ? 2 : 1;
        if (original) return 10;
        if (kind == "descriptive") return 16;
        if (kind == "dubbed-auto") return 15;
        if (kind == "dubbed") return 14;
        return isDefault == true ? 11 : string.IsNullOrEmpty(code) ? 12 : 13;
    }

    static bool IsOriginal(string? name, string? kind) =>
        kind == "original" || name?.Contains("original", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>"English (original)", "Hindi (AI dub)", "Spanish (dub)".</summary>
    public static string Label(string? code, string? name, string? kind)
    {
        if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(name)) return "Default";
        var language = EnglishName(code) ?? name ?? code!;
        return language + (IsOriginal(name, kind) ? " (original)"
            : kind switch { "dubbed-auto" => " (AI dub)", "dubbed" => " (dub)", "descriptive" => " (audio description)", _ => "" });
    }

    static string? EnglishName(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        try
        {
            var c = CultureInfo.GetCultureInfo(code.StartsWith("iw") ? "he" + code[2..] : code);
            return c.EnglishName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ? null : c.EnglishName;
        }
        catch (CultureNotFoundException) { return null; }
    }

    // ---------- HLS (live streams) ----------

    public sealed record HlsAudio(string Group, string Code, string Name, string Uri, string? Kind)
    {
        public string Key => $"{Code}|{Kind}";
    }

    public static List<HlsAudio> ParseHls(string master)
    {
        var list = new List<HlsAudio>();
        foreach (Match m in HlsMedia().Matches(master))
        {
            var a = m.Groups[1].Value;
            string Attr(string key) => Regex.Match(a, "(?:^|,)" + key + "=\"([^\"]*)\"").Groups[1].Value;
            if (!a.Contains("TYPE=AUDIO") || Attr("URI").Length == 0) continue;
            list.Add(new HlsAudio(Attr("GROUP-ID"), Attr("LANGUAGE"), Attr("NAME"), Attr("URI"), HlsKind(Attr("YT-EXT-XTAGS"), Attr("NAME"))));
        }
        return list;
    }

    [GeneratedRegex(@"#EXT-X-MEDIA:([^\r\n]*)")]
    private static partial Regex HlsMedia();

    static string? HlsKind(string xtags, string name)
    {
        var text = name;
        try
        {
            var b64 = xtags.Replace('-', '+').Replace('_', '/');
            text += " " + Encoding.Latin1.GetString(Convert.FromBase64String(b64.PadRight((b64.Length + 3) / 4 * 4, '=')));
        }
        catch (FormatException) { }
        return text.Contains("dubbed-auto") ? "dubbed-auto" : text.Contains("dubbed") ? "dubbed"
            : text.Contains("descriptive") ? "descriptive" : text.Contains("original") ? "original" : null;
    }
}
