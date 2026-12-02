using System.Globalization;
using System.Text;

namespace YouTubeApp.Services;

/// <summary>Decides which settings match what's typed in the Settings search box.</summary>
public static class SettingsSearch
{
    /// <summary>What people might call a setting, besides its own name and description.</summary>
    static readonly Dictionary<string, string> AlsoKnownAs = new()
    {
        ["App theme"] = "dark mode light mode night colour color appearance black white mica",
        ["Ambient light"] = "ambient mode glow lighting backlight cinematic flash flashing epilepsy photosensitive lights performance",
        ["Home opens on"] = "homepage start page default tab recommendations feed first",
        ["Search suggestions"] = "autocomplete auto complete typing",
        ["Default video quality"] = "resolution hd fhd uhd 4k sharp blurry data saver bandwidth internet usage",
        ["Default playback speed"] = "faster slower rate fast slow 2x",
        ["Audio language"] = "dub dubbed dubbing voice track original sound spoken",
        ["Autoplay"] = "auto play next video up next automatically continue",
        ["Resume where you left off"] = "continue watching position remember progress",
        ["Theater mode"] = "theatre cinema wide screen player size",
        ["Show captions automatically"] = "subtitles subs cc closed captions text",
        ["Caption language"] = "subtitles subs cc translate translation",
        ["Caption size"] = "subtitles subs cc font text bigger smaller",
        ["Lines shown"] = "captions subtitles subs cc lines length amount",
        ["Desktop notifications"] = "alerts popup pop up toast uploads banner",
        ["Check for new uploads"] = "refresh interval frequency how often notifications",
        ["Notification sound"] = "audio mute silent quiet noise ding",
        ["Unread count on the bell"] = "badge red number notifications",
        ["New uploads"] = "test notification check now",
        ["Open YouTube links in FluentTube"] = "default app default browser whatsapp discord telegram mail url urls hyperlink handler external other apps associate association links",
        ["When you click a YouTube link"] = "ask always prompt question dialog default url links whatsapp",
        ["Other links open in"] = "default browser edge chrome firefox opera url links websites",
        ["Start with Windows"] = "startup launch boot sign in login automatically open autostart",
        ["Keep running in the background"] = "tray close quit exit minimize minimise hide x button stay open",
        ["Reopen your tabs"] = "restore session remember last time startup",
        ["Pause watch history"] = "incognito private stop recording tracking",
        ["Watch history"] = "clear delete erase remove privacy",
        ["Watch later"] = "clear delete remove saved list",
        ["\"Not interested\" choices"] = "reset blocked hidden channels recommendations for you don't recommend unblock",
        ["Import from Google Takeout"] = "export history backup transfer youtube data zip",
        ["Your channel"] = "profile",
        ["Posting comments"] = "comment reply permission allow post write scope",
        ["Google API credentials"] = "client id secret oauth key console expired",
        ["Download updates automatically"] = "auto update upgrade new version",
        ["Your data"] = "folder files log storage location disk space size backup",
        ["FluentTube"] = "about version source code github open source",
        ["Keyboard shortcuts"] = "keys hotkeys keybinds controls",
    };

    public static string KeywordsFor(string title) => AlsoKnownAs.GetValueOrDefault(title, "");

    /// <summary>Titles that have extra words; a test checks each still names a real setting.</summary>
    public static IEnumerable<string> KnownTitles => AlsoKnownAs.Keys;

    /// <summary>Lower case, without accents or punctuation, so "theatre-mode" and "Théâtre mode" read the same.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark || c is '\'' or '’') continue;
            sb.Append(char.IsLetterOrDigit(c) || category is UnicodeCategory.SpacingCombiningMark || c == '+' ? c : ' ');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Every word typed has to be found: at the start of a word anywhere, or anywhere at all in the name itself.
    /// Small words that carry no meaning are ignored, so "how to turn off the glow" finds the glow.
    /// </summary>
    public static bool Matches(string query, string title, string everythingElse)
    {
        var words = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var meaningful = words.Where(w => !Filler.Contains(w)).ToArray();
        if (meaningful.Length == 0) meaningful = words;
        if (meaningful.Length == 0) return true;

        var name = Normalize(title);
        var all = (name + " " + Normalize(KeywordsFor(title)) + " " + Normalize(everythingElse)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return meaningful.All(w => (w.Length > 2 && name.Contains(w)) || all.Any(x => x.StartsWith(w, StringComparison.Ordinal)));
    }

    static readonly HashSet<string> Filler =
        ["a", "an", "the", "to", "of", "in", "on", "my", "i", "it", "is", "how", "do", "can", "want", "turn", "off", "set", "setting", "settings", "change", "enable", "disable", "option", "please"];
}
