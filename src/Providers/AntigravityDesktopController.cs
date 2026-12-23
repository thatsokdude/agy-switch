using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Safely detects, stops, and relaunches Antigravity Desktop App (Antigravity.exe + its bundled language_server.exe).
    /// Includes a process-tree self-hosting guard (mirroring Codex Account Switcher's DesktopProcessTree)
    /// so Switcher never kills its own parent if launched from inside Antigravity Desktop App.
    /// Never touches standalone agy CLI processes.
    /// </summary>
    public sealed class AntigravityDesktopController
    {
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        public string FindDesktopExecutable()
        {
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
                    return Path.GetFullPath(path);
                }
            }

            // Check running Antigravity process path as fallback
            foreach (Process p in Process.GetProcessesByName("Antigravity"))
            {
                try
                {
                    string exe = TryGetProcessImagePath(p.Id);
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        return Path.GetFullPath(exe);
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
            List<int> result = new List<int>();
            string installDir = string.IsNullOrEmpty(desktopExePath)
                ? string.Empty
                : Path.GetDirectoryName(Path.GetFullPath(desktopExePath));
            if (!string.IsNullOrEmpty(installDir) && !installDir.EndsWith("\\"))
            {
                installDir += "\\";
            }

            int selfPid = Process.GetCurrentProcess().Id;
            Dictionary<int, int> parentMap;
            Dictionary<int, string> nameMap;
            ReadProcessSnapshot(out parentMap, out nameMap);

            foreach (KeyValuePair<int, string> kv in nameMap)
            {
                int pid = kv.Key;
                if (pid <= 4 || pid == selfPid) continue;
                string procName = kv.Value ?? string.Empty;

                bool nameMatch =
                    procName.Equals("Antigravity.exe", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("language_server.exe", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("agy-desktop-helper.exe", StringComparison.OrdinalIgnoreCase) ||
                    procName.Equals("agy-desktop-rtc.exe", StringComparison.OrdinalIgnoreCase);

                if (!nameMatch) continue;

                string imagePath = TryGetProcessImagePath(pid);
                if (!string.IsNullOrEmpty(installDir))
                {
                    if (!string.IsNullOrEmpty(imagePath) &&
                        imagePath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(pid);
                    }
                    else if (string.IsNullOrEmpty(imagePath) && procName.Equals("Antigravity.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(pid);
                    }
                }
                else if (procName.Equals("Antigravity.exe", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(pid);
                }
            }

            return result;
        }

        public bool IsDesktopAppRunning(string desktopExePath)
        {
            return FindDesktopProcessIds(desktopExePath).Count > 0;
        }

        /// <summary>
        /// Walks parent PIDs from the current process up to root. Returns true if any ancestor
        /// is an Antigravity Desktop App process inside the Antigravity install folder.
        /// </summary>
        public bool IsSelfHostedInsideDesktopApp(string desktopExePath)
        {
            List<int> desktopPids = FindDesktopProcessIds(desktopExePath);
            if (desktopPids.Count == 0) return false;
            HashSet<int> desktopSet = new HashSet<int>(desktopPids);

            Dictionary<int, int> parentMap;
            Dictionary<int, string> nameMap;
            ReadProcessSnapshot(out parentMap, out nameMap);

            int current = Process.GetCurrentProcess().Id;
            HashSet<int> visited = new HashSet<int>();
            int guard = 0;
            while (guard++ < 64 && visited.Add(current))
            {
                int parent;
                if (!parentMap.TryGetValue(current, out parent) || parent <= 0 || parent == current)
                {
                    break;
                }
                if (desktopSet.Contains(parent))
                {
                    return true;
                }
                current = parent;
            }
            return false;
        }

        public async Task<bool> CloseDesktopAppAsync(string desktopExePath, CancellationToken ct, Action<string> onStatus)
        {
            List<int> pids = FindDesktopProcessIds(desktopExePath);
            if (pids.Count == 0)
            {
                return false;
            }

            if (IsSelfHostedInsideDesktopApp(desktopExePath))
            {
                throw new InvalidOperationException(
                    "Antigravity Desktop App contains this switcher process. Launch Antigravity Account Switcher directly from Windows (not from inside Antigravity) or close Antigravity manually before switching; the account was not changed.");
            }

            if (onStatus != null)
            {
                onStatus("Closing Antigravity Desktop App...");
            }

            // Phase 1: Politely ask top-level Antigravity windows to close so Electron flushes clean state.
            foreach (int pid in pids)
            {
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                        {
                            p.CloseMainWindow();
                        }
                    }
                }
                catch { }
            }

            DateTime gracefulDeadline = DateTime.UtcNow.AddMilliseconds(1800);
            while (DateTime.UtcNow < gracefulDeadline)
            {
                ct.ThrowIfCancellationRequested();
                if (FindDesktopProcessIds(desktopExePath).Count == 0)
                {
                    return true;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            // Phase 2: Cleanly stop any remaining Antigravity Desktop + bundled language_server processes.
            List<int> remaining = FindDesktopProcessIds(desktopExePath);
            foreach (int pid in remaining)
            {
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (!p.HasExited)
                        {
                            p.Kill();
                        }
                    }
                }
                catch { }
            }

            DateTime hardDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < hardDeadline)
            {
                ct.ThrowIfCancellationRequested();
                if (FindDesktopProcessIds(desktopExePath).Count == 0)
                {
                    // Brief settle delay so Windows releases lockfile & WinCred handles.
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    return true;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            throw new TimeoutException(
                "Antigravity Desktop App or its language server did not exit within 10 seconds. Close it manually before switching; the account was not changed.");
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

        private static void ReadProcessSnapshot(out Dictionary<int, int> parentMap, out Dictionary<int, string> nameMap)
        {
            parentMap = new Dictionary<int, int>();
            nameMap = new Dictionary<int, string>();

            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            {
                return;
            }
            try
            {
                PROCESSENTRY32W entry = new PROCESSENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (Process32First(snap, ref entry))
                {
                    do
                    {
                        int pid = unchecked((int)entry.th32ProcessID);
                        int ppid = unchecked((int)entry.th32ParentProcessID);
                        parentMap[pid] = ppid;
                        nameMap[pid] = entry.szExeFile ?? string.Empty;
                    }
                    while (Process32Next(snap, ref entry));
                }
            }
            finally
            {
                CloseHandle(snap);
            }
        }

        private static string TryGetProcessImagePath(int pid)
        {
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(hProc, 0, sb, ref size))
                {
                    return sb.ToString(0, size);
                }
                return string.Empty;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
    }
}
