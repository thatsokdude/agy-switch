using System;
using System.IO;
using System.Text;

namespace AntigravitySwitcher.Core
{
    /// <summary>
    /// Thread-safe, strictly non-secret rotating diagnostic logger (%LOCALAPPDATA%\AntigravityAccountSwitcher\logs\agyswitch.log).
    /// Caps log size at 256 KB with single-backup rotation. Never logs tokens or secret payloads.
    /// </summary>
    public static class AppLogger
    {
        private const long MaxLogBytes = 256 * 1024;
        private static readonly object LockObj = new object();
        private static string _logPath;

        public static void Initialize(string dataHome)
        {
            if (string.IsNullOrWhiteSpace(dataHome)) return;
            try
            {
                string logDir = Path.Combine(dataHome, "logs");
                if (!Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }
                _logPath = Path.Combine(logDir, "agyswitch.log");
            }
            catch { }
        }

        public static string LogFilePath { get { return _logPath ?? string.Empty; } }

        public static void Info(string category, string message)
        {
            Write("INFO", category, message, null);
        }

        public static void Warn(string category, string message)
        {
            Write("WARN", category, message, null);
        }

        public static void Error(string category, string message, Exception ex)
        {
            Write("ERROR", category, message, ex);
        }

        private static void Write(string level, string category, string message, Exception ex)
        {
            string path = _logPath;
            if (string.IsNullOrEmpty(path)) return;

            lock (LockObj)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Length >= MaxLogBytes)
                        {
                            string prev = path + ".1";
                            if (File.Exists(prev)) File.Delete(prev);
                            File.Move(path, prev);
                        }
                    }

                    StringBuilder sb = new StringBuilder();
                    sb.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
                    sb.Append(" [").Append(level).Append("] [").Append(category ?? "App").Append("] ");
                    sb.AppendLine(message ?? string.Empty);
                    if (ex != null)
                    {
                        sb.Append("  Exception: ").Append(ex.GetType().Name).Append(": ").AppendLine(ex.Message);
                        if (!string.IsNullOrEmpty(ex.StackTrace))
                        {
                            string[] lines = ex.StackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            int limit = Math.Min(lines.Length, 8);
                            for (int i = 0; i < limit; i++)
                            {
                                sb.Append("    ").AppendLine(lines[i].Trim());
                            }
                        }
                    }

                    File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                catch
                {
                    // Logging must never crash the application.
                }
            }
        }
    }
}
