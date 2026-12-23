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
    /// Shared native Windows process inspection & safe shutdown helper used by
    /// Antigravity, Codex, and Qoder Desktop App controllers.
    /// Includes a parent-PID self-hosting check so AGY Switch never kills its own parent.
    /// </summary>
    public static class DesktopProcessHelper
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

        public static void ReadProcessSnapshot(out Dictionary<int, int> parentMap, out Dictionary<int, string> nameMap)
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

        public static string TryGetProcessImagePath(int pid)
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

        public static List<int> FindMatchingProcessIds(string installDir, string[] exeNames, string[] fallbackPrimaryNames)
        {
            List<int> result = new List<int>();
            string normalizedDir = string.IsNullOrWhiteSpace(installDir)
                ? string.Empty
                : Path.GetFullPath(installDir);
            if (!string.IsNullOrEmpty(normalizedDir) && !normalizedDir.EndsWith("\\"))
            {
                normalizedDir += "\\";
            }

            HashSet<string> allowed = new HashSet<string>(exeNames ?? new string[0], StringComparer.OrdinalIgnoreCase);
            HashSet<string> fallback = new HashSet<string>(fallbackPrimaryNames ?? new string[0], StringComparer.OrdinalIgnoreCase);

            int selfPid = Process.GetCurrentProcess().Id;
            Dictionary<int, int> parentMap;
            Dictionary<int, string> nameMap;
            ReadProcessSnapshot(out parentMap, out nameMap);

            foreach (KeyValuePair<int, string> kv in nameMap)
            {
                int pid = kv.Key;
                if (pid <= 4 || pid == selfPid) continue;
                string procName = kv.Value ?? string.Empty;
                if (!allowed.Contains(procName)) continue;

                string imagePath = TryGetProcessImagePath(pid);
                if (!string.IsNullOrEmpty(normalizedDir))
                {
                    if (!string.IsNullOrEmpty(imagePath) &&
                        imagePath.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(pid);
                    }
                    else if (string.IsNullOrEmpty(imagePath) && fallback.Contains(procName))
                    {
                        result.Add(pid);
                    }
                }
                else if (fallback.Contains(procName))
                {
                    result.Add(pid);
                }
            }

            return result;
        }

        public static bool IsSelfHostedInside(List<int> targetPids)
        {
            if (targetPids == null || targetPids.Count == 0) return false;
            HashSet<int> set = new HashSet<int>(targetPids);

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
                if (set.Contains(parent))
                {
                    return true;
                }
                current = parent;
            }
            return false;
        }

        public static async Task<bool> CloseProcessesAsync(
            string appDisplayName,
            Func<List<int>> findPids,
            CancellationToken ct,
            Action<string> onStatus)
        {
            List<int> pids = findPids();
            if (pids.Count == 0)
            {
                return false;
            }

            if (IsSelfHostedInside(pids))
            {
                throw new InvalidOperationException(string.Format(
                    "{0} contains this switcher process. Launch AGY Switch directly from Windows (not from inside {0}) or close {0} manually before switching; the account was not changed.",
                    appDisplayName));
            }

            if (onStatus != null)
            {
                onStatus("Closing " + appDisplayName + "...");
            }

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
                if (findPids().Count == 0)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    return true;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            foreach (int pid in findPids())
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
                if (findPids().Count == 0)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    return true;
                }
                await Task.Delay(150, ct).ConfigureAwait(false);
            }

            throw new TimeoutException(string.Format(
                "{0} or its helper processes did not exit within 10 seconds. Close it manually before switching; the account was not changed.",
                appDisplayName));
        }
    }
}
