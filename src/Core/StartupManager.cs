using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace AntigravitySwitcher.Core
{
    public static class StartupManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "AntigravityAccountSwitcher";

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(ValueName);
                    return val != null && !string.IsNullOrWhiteSpace(Convert.ToString(val));
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetEnabled(bool enable)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return;
                if (enable)
                {
                    string exe = Process.GetCurrentProcess().MainModule.FileName;
                    key.SetValue(ValueName, "\"" + exe + "\" --background", RegistryValueKind.String);
                }
                else
                {
                    if (key.GetValue(ValueName) != null)
                    {
                        key.DeleteValue(ValueName, false);
                    }
                }
            }
        }
    }
}
