#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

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

        /// <summary>"patient": tries again for a moment if it can't be read, because it may just be being saved.</summary>
        public static LinkConfig Load(string path, bool patient = false)
        {
            var c = new LinkConfig();
            string[] lines = null;
            for (var tries = patient ? 10 : 1; lines == null && tries > 0; tries--)
            {
                try
                {
                    // without getting in the way of it being replaced meanwhile
                    using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                        lines = r.ReadToEnd().Split('\n');
                }
                catch { if (tries > 1) Thread.Sleep(15); }   // after the last: YouTube links ask, everything else goes to Edge
            }
            foreach (var line in lines ?? new string[0])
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
            return c;
        }

        public void Save(string path)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(tmp, new List<string> { "mode=" + Mode, "app=" + AppPath, "browser=" + BrowserId, "browserName=" + BrowserName, "browserCommand=" + BrowserCommand });
            for (var tries = 10; ; tries--)
                try
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                    return;
                }
                catch
                {
                    if (tries > 1) { Thread.Sleep(15); continue; }   // being read right now
                    try { File.Copy(tmp, path, true); } finally { File.Delete(tmp); }
                    return;
                }
        }
    }
}
