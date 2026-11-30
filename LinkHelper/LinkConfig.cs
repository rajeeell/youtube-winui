#nullable disable
using System;
using System.Collections.Generic;
using System.IO;

namespace FluentTubeLink
{
    /// <summary>The few choices the helper needs, in link.ini next to it. The app writes it; "remember my choice" updates it.</summary>
    public sealed class LinkConfig
    {
        public const string Ask = "ask", App = "app", Browser = "browser";

        /// <summary>What to do with YouTube links: ask, app or browser.</summary>
        public string Mode = Ask;
        /// <summary>FluentTube.exe.</summary>
        public string AppPath = "";
        /// <summary>The browser everything else opens in: its ID in Windows, its name, and the command it had (in case the ID goes away).</summary>
        public string BrowserId = "", BrowserName = "", BrowserCommand = "";

        public static LinkConfig Load(string path)
        {
            var c = new LinkConfig();
            try
            {
                foreach (var line in File.ReadAllLines(path))
                {
                    var i = line.IndexOf('=');
                    if (i <= 0) continue;
                    var value = line.Substring(i + 1).Trim();
                    switch (line.Substring(0, i).Trim())
                    {
                        case "mode": if (value == Ask || value == App || value == Browser) c.Mode = value; break;
                        case "app": c.AppPath = value; break;
                        case "browser": c.BrowserId = value; break;
                        case "browserName": c.BrowserName = value; break;
                        case "browserCommand": c.BrowserCommand = value; break;
                    }
                }
            }
            catch { /* defaults: YouTube links ask, everything else goes to Edge */ }
            return c;
        }

        public void Save(string path)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(tmp, new List<string> { "mode=" + Mode, "app=" + AppPath, "browser=" + BrowserId, "browserName=" + BrowserName, "browserCommand=" + BrowserCommand });
            try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
            catch { try { File.Copy(tmp, path, true); } finally { File.Delete(tmp); } }
        }
    }
}
