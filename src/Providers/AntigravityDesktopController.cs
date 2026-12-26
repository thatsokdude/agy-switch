using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Detects, stops, and relaunches Antigravity Desktop App (Antigravity.exe + bundled language_server.exe)
    /// using the shared DesktopProcessHelper with parent-PID self-hosting protection.
    /// Never touches standalone agy CLI processes.
    /// </summary>
    public sealed class AntigravityDesktopController
    {
        private static readonly string[] AntigravityProcessNames = new[]
        {
            "Antigravity.exe",
            "language_server.exe",
            "agy-desktop-helper.exe",
            "agy-desktop-rtc.exe"
        };

        private string _cachedExePath;
        private DateTime _cachedAtUtc = DateTime.MinValue;

        public string FindDesktopExecutable()
        {
            if (!string.IsNullOrEmpty(_cachedExePath) &&
                (DateTime.UtcNow - _cachedAtUtc) < TimeSpan.FromMinutes(2) &&
                File.Exists(_cachedExePath))
            {
                return _cachedExePath;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates = new[]
            {
                Path.Combine(localAppData, "Programs", "antigravity", "Antigravity.exe"),
                Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Antigravity", "Antigravity.exe")
            };

            foreach (string path in candidates)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    _cachedExePath = Path.GetFullPath(path);
                    _cachedAtUtc = DateTime.UtcNow;
                    return _cachedExePath;
                }
            }

            foreach (Process p in Process.GetProcessesByName("Antigravity"))
            {
                try
                {
                    string exe = DesktopProcessHelper.TryGetProcessImagePath(p.Id);
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        _cachedExePath = Path.GetFullPath(exe);
                        _cachedAtUtc = DateTime.UtcNow;
                        return _cachedExePath;
                    }
                }
                catch { }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            return string.Empty;
        }

        public string ReadInstalledVersion(string desktopExePath)
        {
            if (string.IsNullOrEmpty(desktopExePath)) return string.Empty;
            try
            {
                string dir = Path.GetDirectoryName(desktopExePath);
                string versionFile = Path.Combine(dir, "version");
                if (File.Exists(versionFile))
                {
                    return File.ReadAllText(versionFile).Trim();
                }
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(desktopExePath);
                if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                {
                    return info.ProductVersion.Trim();
                }
            }
            catch { }
            return string.Empty;
        }

        public List<int> FindDesktopProcessIds(string desktopExePath)
        {
            string dir = string.IsNullOrEmpty(desktopExePath) ? string.Empty : Path.GetDirectoryName(desktopExePath);
            return DesktopProcessHelper.FindMatchingProcessIds(dir, AntigravityProcessNames, new[] { "Antigravity.exe" });
        }

        public bool IsDesktopAppRunning(string desktopExePath)
        {
            return FindDesktopProcessIds(desktopExePath).Count > 0;
        }

        public bool IsSelfHostedInsideDesktopApp(string desktopExePath)
        {
            return DesktopProcessHelper.IsSelfHostedInside(FindDesktopProcessIds(desktopExePath));
        }

        public Task<bool> CloseDesktopAppAsync(string desktopExePath, CancellationToken ct, Action<string> onStatus)
        {
            return DesktopProcessHelper.CloseProcessesAsync(
                "Antigravity Desktop App",
                delegate { return FindDesktopProcessIds(desktopExePath); },
                ct,
                onStatus);
        }

        public void LaunchDesktopApp(string desktopExePath)
        {
            if (string.IsNullOrEmpty(desktopExePath) || !File.Exists(desktopExePath))
            {
                throw new InvalidOperationException("Antigravity Desktop App executable was not found.");
            }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = desktopExePath;
            psi.WorkingDirectory = Path.GetDirectoryName(desktopExePath);
            psi.UseShellExecute = true;
            Process.Start(psi);
        }
    }
}
