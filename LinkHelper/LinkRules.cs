#nullable disable
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace FluentTubeLink
{
    /// <summary>Which web links FluentTube can show. Compiled into both the link helper and the app, so they always agree.</summary>
    public static class LinkRules
    {
        static readonly string[] Hosts = { "youtube.com", "www.youtube.com", "m.youtube.com", "youtube-nocookie.com", "www.youtube-nocookie.com" };
        const RegexOptions Opt = RegexOptions.CultureInvariant | RegexOptions.ECMAScript;   // \w and digits are ASCII only, as in YouTube's ids

        /// <summary>Whether FluentTube can show a link. Anything it can't goes to the browser.</summary>
        public static bool IsForApp(string url) { return Parse(url) != null; }

        /// <summary>
        /// What a link points at: { kind, id, playlist, time }. Videos, Shorts, live streams, playlists, channels, searches and
        /// the home page. Null for anything else (YouTube Music, Studio, community posts, clips, other sites, addresses that
        /// only look like YouTube, names FluentTube can't look up).
        /// </summary>
        public static string[] Parse(string url)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return null;
            if (u.Scheme != "https" && u.Scheme != "http") return null;
            if (!u.IsDefaultPort || u.UserInfo.Length > 0) return null;

            var host = u.Host.ToLowerInvariant();
            var path = u.AbsolutePath;
            var list = Find(u.Query, @"[?&]list=([\w-]{3,})(?:&|$)") ?? "";   // WL and LL (your private lists) only work on youtube.com
            var time = Find(u.Query, @"[?&]t=([0-9hms]+)(?:&|$)") ?? Find(u.Fragment, @"[#&]t=([0-9hms]+)(?:&|$)") ?? "";
            string id;
            if (host == "youtu.be" || host == "www.youtu.be")
                return (id = Find(path, @"^/([\w-]{11})/?$")) != null ? new[] { "watch", id, list, time } : null;
            if (!Hosts.Contains(host)) return null;

            if (path == "/") return host.IndexOf("nocookie", StringComparison.Ordinal) < 0 ? new[] { "home", "", "", "" } : null;
            if (path == "/watch" || path == "/watch/")
                return (id = Find(u.Query, @"[?&]v=([\w-]{11})(?:&|$)")) != null ? new[] { "watch", id, list, time } : null;
            if (path == "/playlist") return list.Length > 0 ? new[] { "playlist", list, "", "" } : null;
            if (path == "/results")
                return (id = Find(u.Query, @"[?&]search_query=([^&]+)")) != null ? new[] { "search", Uri.UnescapeDataString(id.Replace('+', ' ')), "", "" } : null;
            if (path == "/embed/videoseries") return list.Length > 0 ? new[] { "playlist", list, "", "" } : null;
            if ((id = Find(path, @"^/shorts/([\w-]{11})/?$")) != null) return new[] { "shorts", id, "", "" };
            if ((id = Find(path, @"^/(?:live|embed|v)/([\w-]{11})/?$")) != null && id != "live_stream") return new[] { "watch", id, list, time };
            if ((id = Find(path, @"^/channel/(UC[\w-]{22})(?:/|$)")) != null) return new[] { "channel", id, "", "" };
            if ((id = Find(path, @"^/c/([A-Za-z0-9]+)(?:/|$)")) != null) return new[] { "channel", "c:" + id, "", "" };
            if ((id = Find(path, @"^/user/([A-Za-z0-9]{1,20})(?:/|$)")) != null) return new[] { "channel", "user:" + id, "", "" };
            return (id = Find(path, @"^/(@[A-Za-z0-9._-]+)(?:/|$)")) != null ? new[] { "channel", id, "", "" } : null;
        }

        static string Find(string text, string pattern)
        {
            var m = Regex.Match(text, pattern, Opt);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// The link in a form that can safely go on a command line (no quotes or spaces that could turn into extra arguments).
        /// Null when it isn't a web link at all.
        /// </summary>
        public static string Clean(string url)
        {
            if (url == null) return null;
            url = url.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
            url = new string(url.Where(c => !char.IsControl(c)).ToArray()).Replace("\"", "%22").Replace(" ", "%20");
            if (url.EndsWith("\\", StringComparison.Ordinal)) url = url.Substring(0, url.Length - 1) + "%5C"; // would escape the closing quote
            Uri u;
            return Uri.TryCreate(url, UriKind.Absolute, out u) && u.Host.Length > 0 ? url : null;
        }
    }
}
