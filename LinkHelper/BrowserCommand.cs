#nullable disable
using System;
using System.IO;

namespace FluentTubeLink
{
    /// <summary>Something to start: a program with its arguments, or (no arguments) an address Windows opens.</summary>
    public sealed class Step
    {
        public string File, Args;
        public override string ToString() { return File + "|" + Args; }
    }

    /// <summary>How Windows says a browser is started. Compiled into both the link helper and the app.</summary>
    public static class BrowserCommand
    {
        /// <summary>Turns a registered command ("C:\...\browser.exe" -url "%1") into something to start.</summary>
        public static Step FromCommand(string command, string url)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            command = command.Trim();
            string file, rest;
            if (command[0] == '"')
            {
                var end = command.IndexOf('"', 1);
                if (end < 0) return null;
                file = command.Substring(1, end - 1);
                rest = command.Substring(end + 1);
            }
            else
            {
                var end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (end < 0) return null;
                file = command.Substring(0, end + 4);
                rest = command.Substring(end + 4);
            }
            file = Environment.ExpandEnvironmentVariables(file);
            if (!System.IO.File.Exists(file) || IsThisProgram(file)) return null;   // never hand a link back to ourselves
            rest = rest.Trim();
            foreach (var mark in new[] { "\"%1\"", "\"%L\"", "\"%l\"", "%1", "%L", "%l" })
                if (rest.Contains(mark))
                {
                    var quoted = mark[0] == '"' || !rest.Contains("--single-argument");   // --single-argument takes the rest as it is
                    return new Step { File = file, Args = rest.Replace(mark, quoted ? "\"" + url + "\"" : url) };
                }
            return new Step { File = file, Args = (rest + " \"" + url + "\"").Trim() };
        }

        static bool IsThisProgram(string file)
        {
            return string.Equals(Path.GetFileName(file), "FluentTubeLink.exe", StringComparison.OrdinalIgnoreCase);
        }
    }
}
