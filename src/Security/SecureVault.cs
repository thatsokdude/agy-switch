using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AntigravitySwitcher.Security
{
    /// <summary>
    /// DPAPI-encrypted local credential vault + retry-hardened atomic file I/O +
    /// symlink/junction rejection + secure zero-wipe + orphaned temp cleanup.
    /// </summary>
    public sealed class SecureVault
    {
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AntigravityAccountSwitcher.Vault.v1");
        private static readonly int[] AtomicRetryDelaysMs = new[] { 40, 90, 160, 280 };

        private readonly string _dataHome;
        private readonly string _vaultDir;

        public SecureVault(string dataHomeOverride)
        {
            if (!string.IsNullOrWhiteSpace(dataHomeOverride))
            {
                _dataHome = Path.GetFullPath(dataHomeOverride);
            }
            else
            {
                string envOverride = Environment.GetEnvironmentVariable("ANTIGRAVITY_SWITCHER_DATA_HOME");
                if (!string.IsNullOrWhiteSpace(envOverride))
                {
                    _dataHome = Path.GetFullPath(envOverride);
                }
                else
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    _dataHome = Path.Combine(localAppData, "AntigravityAccountSwitcher");
                }
            }

            _vaultDir = Path.Combine(_dataHome, "vault");
            EnsureSafeDirectory(_dataHome);
            EnsureSafeDirectory(_vaultDir);
        }

        public string DataHome { get { return _dataHome; } }
        public string VaultDir { get { return _vaultDir; } }
        public string TempDir { get { return Path.Combine(_dataHome, "tmp"); } }
        public string IndexPath { get { return Path.Combine(_dataHome, "profiles.json"); } }
        public string SettingsPath { get { return Path.Combine(_dataHome, "settings.json"); } }
        public string UsageCachePath { get { return Path.Combine(_dataHome, "usage-cache.json"); } }

        public string GetCredentialPath(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId))
            {
                throw new ArgumentException("Account ID is required.", "accountId");
            }
            foreach (char ch in accountId)
            {
                if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')
                {
                    throw new InvalidOperationException("Account ID contains invalid path characters.");
                }
            }
            string full = Path.GetFullPath(Path.Combine(_vaultDir, accountId + ".cred.dpapi"));
            string rootPrefix = _vaultDir.EndsWith("\\") ? _vaultDir : (_vaultDir + "\\");
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Credential path escapes vault directory.");
            }
            return full;
        }

        public void SaveCredentialBytes(string accountId, byte[] plaintext)
        {
            if (plaintext == null || plaintext.Length == 0)
            {
                throw new ArgumentException("Plaintext credential cannot be empty.", "plaintext");
            }
            EnsureSafeDirectory(_vaultDir);
            string path = GetCredentialPath(accountId);
            AssertNoReparsePoint(path);

            byte[] encrypted = ProtectedData.Protect(plaintext, DpapiEntropy, DataProtectionScope.CurrentUser);
            WriteAtomicBytes(path, encrypted);
        }

        public byte[] LoadCredentialBytes(string accountId)
        {
            string path = GetCredentialPath(accountId);
            if (!File.Exists(path))
            {
                return null;
            }
            AssertNoReparsePoint(path);
            byte[] encrypted = File.ReadAllBytes(path);
            if (encrypted == null || encrypted.Length == 0)
            {
                throw new InvalidOperationException("Saved credential file is empty.");
            }
            return ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
        }

        public bool HasCredential(string accountId)
        {
            string path = GetCredentialPath(accountId);
            return File.Exists(path);
        }

        public void DeleteCredential(string accountId)
        {
            string path = GetCredentialPath(accountId);
            SecureDeleteFile(path);
        }

        /// <summary>
        /// Cleans up stale isolated temp folders left behind by an interrupted login or quota probe.
        /// </summary>
        public void CleanupOrphanedTempFolders()
        {
            try
            {
                if (Directory.Exists(TempDir))
                {
                    foreach (string dir in Directory.GetDirectories(TempDir))
                    {
                        try
                        {
                            DirectoryInfo di = new DirectoryInfo(dir);
                            if ((DateTime.UtcNow - di.LastWriteTimeUtc) > TimeSpan.FromMinutes(10))
                            {
                                SecureDeleteDirectory(dir);
                            }
                        }
                        catch { }
                    }
                }

                string sysTmp = Path.GetTempPath();
                foreach (string prefix in new[] { "agy-desktop-usage-*", "agy-desktop-login-*" })
                {
                    foreach (string dir in Directory.GetDirectories(sysTmp, prefix))
                    {
                        try
                        {
                            DirectoryInfo di = new DirectoryInfo(dir);
                            if ((DateTime.UtcNow - di.LastWriteTimeUtc) > TimeSpan.FromMinutes(10))
                            {
                                SecureDeleteDirectory(dir);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        public static void EnsureSafeDirectory(string dirPath)
        {
            string full = Path.GetFullPath(dirPath);
            if (Directory.Exists(full))
            {
                AssertNoReparsePoint(full);
                return;
            }
            Directory.CreateDirectory(full);
            AssertNoReparsePoint(full);
        }

        public static void AssertNoReparsePoint(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string current = Path.GetFullPath(path);
            string root = Path.GetPathRoot(current);

            while (!string.IsNullOrEmpty(current) && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    FileAttributes attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidOperationException("Account storage cannot use symbolic links or junctions: " + current);
                    }
                }
                current = Path.GetDirectoryName(current);
            }
        }

        public static void WriteAtomicText(string targetPath, string content)
        {
            WriteAtomicBytes(targetPath, new UTF8Encoding(false).GetBytes(content ?? string.Empty));
        }

        /// <summary>
        /// Writes bytes to a temp sibling file and atomically replaces the target with bounded
        /// Windows AV/indexer retry delays (40, 90, 160, 280 ms) so transient locks never fail a switch.
        /// </summary>
        public static void WriteAtomicBytes(string targetPath, byte[] data)
        {
            string fullTarget = Path.GetFullPath(targetPath);
            string dir = Path.GetDirectoryName(fullTarget);
            EnsureSafeDirectory(dir);
            AssertNoReparsePoint(fullTarget);

            string tmp = Path.Combine(dir, ".switcher-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }

                Exception lastErr = null;
                for (int attempt = 0; attempt <= AtomicRetryDelaysMs.Length; attempt++)
                {
                    if (attempt > 0)
                    {
                        Thread.Sleep(AtomicRetryDelaysMs[attempt - 1]);
                    }
                    try
                    {
                        if (File.Exists(fullTarget))
                        {
                            File.Replace(tmp, fullTarget, null, true);
                        }
                        else
                        {
                            File.Move(tmp, fullTarget);
                        }
                        lastErr = null;
                        break;
                    }
                    catch (IOException ex)
                    {
                        lastErr = ex;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        lastErr = ex;
                    }
                }

                if (lastErr != null)
                {
                    // Final fallback: direct overwrite when File.Replace is blocked by an ACL/handle quirk
                    using (FileStream fs = new FileStream(fullTarget, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(data, 0, data.Length);
                        fs.Flush(true);
                    }
                }
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { SecureDeleteFile(tmp); } catch { }
                }
            }
        }

        public static void SecureDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }
            AssertNoReparsePoint(path);
            try
            {
                FileInfo fi = new FileInfo(path);
                if (fi.Length > 0 && fi.Length <= 10 * 1024 * 1024)
                {
                    byte[] zeros = new byte[Math.Min(4096, (int)fi.Length)];
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        long remaining = fi.Length;
                        while (remaining > 0)
                        {
                            int chunk = (int)Math.Min(zeros.Length, remaining);
                            fs.Write(zeros, 0, chunk);
                            remaining -= chunk;
                        }
                        fs.Flush(true);
                    }
                }
            }
            catch
            {
                // Best-effort overwrite before unlink.
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    File.Delete(path);
                    return;
                }
                catch (IOException)
                {
                    if (attempt == 2) throw;
                    Thread.Sleep(60);
                }
            }
        }

        public static void SecureDeleteDirectory(string dirPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            {
                return;
            }
            try
            {
                foreach (string file in Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    try { SecureDeleteFile(file); } catch { }
                }
                Directory.Delete(dirPath, true);
            }
            catch
            {
                // Best-effort cleanup of temp isolation directory.
            }
        }

        public static void ZeroBytes(byte[] buffer)
        {
            if (buffer != null && buffer.Length > 0)
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
        }
    }
}
