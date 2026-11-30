using System;
using System.Runtime.InteropServices;

namespace FluentTubeLink
{
    /// <summary>"Open this YouTube link with…", using Windows' own task dialog.</summary>
    static class AskDialog
    {
        const int AppButton = 101, BrowserButton = 102;

        /// <summary>True: FluentTube. False: the browser. Null: closed without choosing.</summary>
        public static bool? Show(string url, string browser, out bool remember)
        {
            if (string.IsNullOrEmpty(browser)) browser = "your browser";
            var shown = url.Length > 90 ? url.Substring(0, 89) + "…" : url;
            var buttons = new[]
            {
                new Button { Id = AppButton, Text = "Open in FluentTube" },
                new Button { Id = BrowserButton, Text = "Open in " + browser },
            };
            var size = Marshal.SizeOf(typeof(Button));
            var memory = Marshal.AllocHGlobal(size * buttons.Length);
            Callback callback = OnEvent;
            try
            {
                for (var i = 0; i < buttons.Length; i++) Marshal.StructureToPtr(buttons[i], memory + i * size, false);
                var config = new Config
                {
                    Size = (uint)Marshal.SizeOf(typeof(Config)),
                    Instance = GetModuleHandle(null),
                    Flags = 0x0008 | 0x0010,   // closing it is fine; the buttons are the big "command link" kind
                    Title = "FluentTube",
                    Icon = (IntPtr)32512,      // this program's own icon
                    Heading = "How do you want to open this YouTube link?",
                    Content = shown,
                    ButtonCount = (uint)buttons.Length,
                    Buttons = memory,
                    DefaultButton = AppButton,
                    Verification = "Always do this for YouTube links",
                    Callback = callback,
                };
                int pressed, radio;
                bool ticked;
                var hr = TaskDialogIndirect(ref config, out pressed, out radio, out ticked);
                if (hr != 0)
                {
                    config.Icon = IntPtr.Zero;   // only the picture can be at fault here: ask without it
                    hr = TaskDialogIndirect(ref config, out pressed, out radio, out ticked);
                }
                Marshal.ThrowExceptionForHR(hr);
                remember = ticked && (pressed == AppButton || pressed == BrowserButton);
                return pressed == AppButton ? true : pressed == BrowserButton ? false : (bool?)null;
            }
            finally
            {
                for (var i = 0; i < buttons.Length; i++) Marshal.DestroyStructure(memory + i * size, typeof(Button));
                Marshal.FreeHGlobal(memory);
                GC.KeepAlive(callback);
            }
        }

        static int OnEvent(IntPtr window, uint message, IntPtr w, IntPtr l, IntPtr data)
        {
            if (message == 5 /* created */)
            {
#if TESTHOOKS
                SetWindowPos(window, IntPtr.Zero, -6000, 100, 0, 0, 0x0001 | 0x0004 | 0x0010);   // out of the way of whoever is using the PC
#else
                SetForegroundWindow(window);
#endif
            }
            return 0;
        }

        delegate int Callback(IntPtr window, uint message, IntPtr w, IntPtr l, IntPtr data);

        [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
        struct Button { public int Id; [MarshalAs(UnmanagedType.LPWStr)] public string Text; }

        [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
        struct Config
        {
            public uint Size;
            public IntPtr Parent, Instance;
            public uint Flags, CommonButtons;
            [MarshalAs(UnmanagedType.LPWStr)] public string Title;
            public IntPtr Icon;
            [MarshalAs(UnmanagedType.LPWStr)] public string Heading;
            [MarshalAs(UnmanagedType.LPWStr)] public string Content;
            public uint ButtonCount;
            public IntPtr Buttons;
            public int DefaultButton;
            public uint RadioCount;
            public IntPtr Radios;
            public int DefaultRadio;
            [MarshalAs(UnmanagedType.LPWStr)] public string Verification;
            [MarshalAs(UnmanagedType.LPWStr)] public string Expanded;
            [MarshalAs(UnmanagedType.LPWStr)] public string ExpandedControl;
            [MarshalAs(UnmanagedType.LPWStr)] public string CollapsedControl;
            public IntPtr FooterIcon;
            [MarshalAs(UnmanagedType.LPWStr)] public string Footer;
            public Callback Callback;
            public IntPtr CallbackData;
            public uint Width;
        }

        [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
        static extern int TaskDialogIndirect(ref Config config, out int button, out int radio, [MarshalAs(UnmanagedType.Bool)] out bool verification);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    }
}
