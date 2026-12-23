using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AntigravitySwitcher.Core
{
    /// <summary>
    /// Controls true separation between Antigravity Desktop App (gemini:antigravity-unified)
    /// and agy CLI (gemini:antigravity) by managing HKCU\Environment\AGY_UNIFIED_LOGIN=0.
    /// </summary>
    public static class CliIsolationManager
    {
        private const string EnvSubKey = "Environment";
        private const string VarName = "AGY_UNIFIED_LOGIN";
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint SMTO_ABORTIFHUNG = 0x0002;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            UIntPtr wParam,
            string lParam,
            uint fuFlags,
            uint uTimeout,
            out UIntPtr lpdwResult);

        /// <summary>
        /// Returns true if AGY_UNIFIED_LOGIN is explicitly set to "0" or "false" in HKCU\Environment,
        /// meaning agy CLI uses its own separate gemini:antigravity credential while Antigravity Desktop
        /// App exclusively uses gemini:antigravity-unified.
        /// </summary>
        public static bool IsCliIsolated()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(EnvSubKey, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(VarName);
                    if (val == null) return false;
                    string s = Convert.ToString(val).Trim();
                    return s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetCliIsolated(bool isolate)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(EnvSubKey, true))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("Could not open HKCU\\Environment registry key.");
                }

                if (isolate)
                {
                    key.SetValue(VarName, "0", RegistryValueKind.String);
                }
                else
                {
                    if (key.GetValue(VarName) != null)
                    {
                        key.DeleteValue(VarName, false);
                    }
                }
            }

            try
            {
                UIntPtr ignored;
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, UIntPtr.Zero, "Environment", SMTO_ABORTIFHUNG, 1500, out ignored);
            }
            catch
            {
                // Best-effort shell notification.
            }
        }
    }
}
