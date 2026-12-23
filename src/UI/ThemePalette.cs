using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace AntigravitySwitcher.UI
{
    /// <summary>
    /// Exact Windows 11 Fluent Light/Dark color palette reverse-engineered from Codex-Account-Switcher.
    /// </summary>
    public sealed class ThemePalette
    {
        public bool IsDark { get; private set; }
        public SolidColorBrush Surface { get; private set; }
        public SolidColorBrush ListSurface { get; private set; }
        public SolidColorBrush Ink { get; private set; }
        public SolidColorBrush Muted { get; private set; }
        public SolidColorBrush Line { get; private set; }
        public SolidColorBrush Accent { get; private set; }
        public SolidColorBrush Selected { get; private set; }
        public SolidColorBrush Hover { get; private set; }
        public SolidColorBrush Warning { get; private set; }
        public SolidColorBrush Track { get; private set; }
        public SolidColorBrush Success { get; private set; }
        public SolidColorBrush Danger { get; private set; }
        public SolidColorBrush AccentText { get; private set; }
        public SolidColorBrush ButtonBg { get; private set; }
        public SolidColorBrush ButtonHover { get; private set; }
        public SolidColorBrush BannerBg { get; private set; }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static bool IsSystemAppsDark()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("AppsUseLightTheme");
                        if (v is int) return ((int)v) == 0;
                    }
                }
            }
            catch { }
            return true;
        }

        public static bool IsSystemTaskbarDark()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("SystemUsesLightTheme");
                        if (v is int) return ((int)v) == 0;
                    }
                }
            }
            catch { }
            return true;
        }

        public static ThemePalette Resolve(string themePreference)
        {
            bool dark;
            if (string.Equals(themePreference, "light", StringComparison.OrdinalIgnoreCase))
            {
                dark = false;
            }
            else if (string.Equals(themePreference, "dark", StringComparison.OrdinalIgnoreCase))
            {
                dark = true;
            }
            else
            {
                dark = IsSystemAppsDark();
            }

            ThemePalette p = new ThemePalette();
            p.IsDark = dark;

            if (dark)
            {
                p.Surface = Freeze("#282828");
                p.ListSurface = Freeze("#2D2D2D");
                p.Ink = Freeze("#FFFFFF");
                p.Muted = Freeze("#BEBEBE");
                p.Line = Freeze("#444444");
                p.Accent = Freeze("#60CDFF");
                p.Selected = Freeze("#293F50");
                p.Hover = Freeze("#15FFFFFF");
                p.Warning = Freeze("#FFB74D");
                p.Track = Freeze("#3E3E3E");
                p.Success = Freeze("#6CCB5F");
                p.Danger = Freeze("#FF6B6B");
                p.AccentText = Freeze("#0D1B24");
                p.ButtonBg = Freeze("#353535");
                p.ButtonHover = Freeze("#424242");
                p.BannerBg = Freeze("#332D22");
            }
            else
            {
                p.Surface = Freeze("#F5F5F5");
                p.ListSurface = Freeze("#FFFFFF");
                p.Ink = Freeze("#1A1A1A");
                p.Muted = Freeze("#666666");
                p.Line = Freeze("#DDDDDD");
                p.Accent = Freeze("#0067C0");
                p.Selected = Freeze("#E2EEFA");
                p.Hover = Freeze("#0C000000");
                p.Warning = Freeze("#B25900");
                p.Track = Freeze("#E6E6E6");
                p.Success = Freeze("#107C10");
                p.Danger = Freeze("#C42B1C");
                p.AccentText = Freeze("#FFFFFF");
                p.ButtonBg = Freeze("#FFFFFF");
                p.ButtonHover = Freeze("#EFEFEF");
                p.BannerBg = Freeze("#FFF4E5");
            }

            return p;
        }

        public static void ApplyWindowTitleBarTheme(Window window, bool isDark)
        {
            if (window == null) return;
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                int darkVal = isDark ? 1 : 0;
                // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Windows 10 2004+ / Windows 11)
                DwmSetWindowAttribute(hwnd, 20, ref darkVal, sizeof(int));
            }
            catch { }
        }

        private static SolidColorBrush Freeze(string hex)
        {
            Color c = (Color)ColorConverter.ConvertFromString(hex);
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
