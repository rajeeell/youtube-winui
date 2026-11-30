using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FluentTubeLink
{
    /// <summary>
    /// Windows starts this with a web link. YouTube links FluentTube can show go to FluentTube (or a question is asked first);
    /// every other link goes on to the browser unchanged. Whatever goes wrong, the link still opens in a browser.
    /// Nothing is logged: no link is ever written to disk.
    /// </summary>
    public static class Program
    {
        /// <summary>Must be the same as in the app's LinkService.</summary>
        public const string OwnId = "FluentTubeURL";

        [STAThread]
        static int Main(string[] args)
        {
            var ini = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "link.ini");
            var config = LinkConfig.Load(ini, patient: true);
            // "--browser <link>": the app hands back a link it can't show
            var forceBrowser = args.Length > 1 && args[0] == "--browser";
            var url = LinkRules.Clean(args.Length == 0 ? null : args[forceBrowser ? 1 : 0]);
            if (url == null) return args.Length == 0 && Start(new Step { File = config.AppPath, Args = "" }) ? 0 : 2;

            var app = false;
            if (!forceBrowser && config.Mode != LinkConfig.Browser && LinkRules.IsForApp(url) && IsInstalled(config.AppPath))
            {
                app = config.Mode == LinkConfig.App;
                if (!app)
                {
                    try
                    {
                        bool remember;
                        var answer = AskDialog.Show(url, config.BrowserName, out remember);
                        if (answer == null) return 0;   // closed: open nothing
                        app = answer.Value;
                        if (remember)
                        {
                            // read it again: settings may have changed while the question was open
                            var latest = LinkConfig.Load(ini, patient: true);
                            latest.Mode = app ? LinkConfig.App : LinkConfig.Browser;
                            try { latest.Save(ini); } catch { }
                        }
                    }
                    catch { app = false; }
                }
            }

            foreach (var step in Plan(url, app, config, CommandOf))
                if (Start(step)) return 0;
            return 1;
        }

        /// <summary>FluentTube can be started now. (During an update its launcher is there, but the program behind it isn't.)</summary>
        public static bool IsInstalled(string path)
        {
            try
            {
                if (!File.Exists(path) || !IsProgram(path)) return false;
                var dir = Path.GetDirectoryName(path);
                return !File.Exists(Path.Combine(dir, "Update.exe")) || File.Exists(Path.Combine(dir, "current", "FluentTube.exe"));
            }
            catch { return false; }
        }

        /// <summary>Has a program's headers. Windows can spend ten seconds inspecting a damaged one before it refuses to start it.</summary>
        static bool IsProgram(string path)
        {
            using (var f = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                var length = f.BaseStream.Length;
                if (length < 1024 || f.ReadUInt16() != 0x5A4D /* MZ */) return false;
                f.BaseStream.Position = 0x3C;
                var header = f.ReadInt32();
                if (header <= 0 || header > length - 4) return false;
                f.BaseStream.Position = header;
                return f.ReadUInt32() == 0x4550 /* PE */;
            }
        }

        /// <summary>What to try, best first, until one starts.</summary>
        public static List<Step> Plan(string url, bool app, LinkConfig config, Func<string, string> commandOf)
        {
            var steps = new List<Step>();
            if (app && config.AppPath.Length > 0) steps.Add(new Step { File = config.AppPath, Args = "--open \"" + url + "\"" });
            foreach (var command in new[]
            {
                config.BrowserId.Length > 0 && config.BrowserId != OwnId ? commandOf(config.BrowserId) : null,
                config.BrowserCommand,
                commandOf("MSEdgeHTM"),
            })
            {
                var step = BrowserCommand.FromCommand(command, url);
                if (step != null && !steps.Exists(s => s.ToString() == step.ToString())) steps.Add(step);
            }
            steps.Add(new Step { File = "microsoft-edge:" + url });   // never plain https: that would come straight back here
            return steps;
        }

        static string CommandOf(string progId)
        {
            try { using (var k = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command")) return k == null ? null : k.GetValue(null) as string; }
            catch { return null; }
        }

        static bool Start(Step step)
        {
            try
            {
                AllowSetForegroundWindow(-1);   // let whatever opens the link come to the front
                var info = step.Args == null ? new ProcessStartInfo(step.File) { UseShellExecute = true }
                    : new ProcessStartInfo(step.File, step.Args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(step.File) };
                using (Process.Start(info)) return true;
            }
            catch { return false; }
        }

        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);
    }
}
