using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Full Qoder Desktop App provider:
    /// - Targets %APPDATA%\com.qoder.app.stable\auth.v1.dat (Electron safeStorage v10 AES-256-GCM)
    /// - Preserves Qoder's Local State key & auth.machine-id untouched (zero anti-abuse spoofing)
    /// - Decrypts in-memory using Windows CNG bcrypt.dll solely to read/verify user.id, user.email,
    ///   user.name, and expiresAt, while storing the exact raw auth.v1.dat bytes in our DPAPI vault
    /// - Cleanly stops Qoder.exe before swapping, syncs back outgoing token, verifies read-back,
    ///   and relaunches Qoder Desktop App immediately
    /// - Native '+ Add Account' safely backs up current auth.v1.dat, launches Qoder's official
    ///   Sign-In screen, waits for the new auth.v1.dat, and restores backup if cancelled!
    /// </summary>
    public sealed class QoderDesktopProvider : IAgentProvider
    {
        public const string ProviderId = "qoder-desktop";

        private static readonly string[] QoderProcessNames = new[]
        {
            "Qoder.exe",
            "Qoder Launcher.exe",
            "appshot_bare_modifier_monitor.exe"
        };

        private readonly string _userDataDir;
        private readonly string _authFilePath;
        private readonly string _localStatePath;
        private readonly string _desktopExeOverride;

        public QoderDesktopProvider()
            : this(null, null)
        {
        }

        public QoderDesktopProvider(string userDataDirOverride, string desktopExeOverride)
        {
            if (!string.IsNullOrWhiteSpace(userDataDirOverride))
            {
                _userDataDir = Path.GetFullPath(userDataDirOverride);
            }
            else
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                _userDataDir = Path.Combine(appData, "com.qoder.app.stable");
            }
            _authFilePath = Path.Combine(_userDataDir, "auth.v1.dat");
            _localStatePath = Path.Combine(_userDataDir, "Local State");
            _desktopExeOverride = desktopExeOverride;
        }

        public string Id { get { return ProviderId; } }
        public string DisplayName { get { return "Qoder Desktop"; } }
        public string ShortName { get { return "Qoder"; } }
        public string ShortTag { get { return "QD"; } }
        public string Description { get { return "Qoder Desktop App (auth.v1.dat safeStorage) 1-click account switching."; } }
        public bool IsImplemented { get { return true; } }
        public bool SupportsCliIsolation { get { return false; } }
        public bool RequiresLiveSessionForLogin { get { return true; } }
        public string TargetCredentialName { get { return @"%APPDATA%\com.qoder.app.stable\auth.v1.dat"; } }
        public string WatchFilePath { get { return _authFilePath; } }

        public ProviderEnvironmentStatus DetectEnvironment()
        {
            ProviderEnvironmentStatus status = new ProviderEnvironmentStatus();
            status.ProviderId = Id;
            status.ProviderDisplayName = DisplayName;

            string exe = FindDesktopExecutable();
            status.DesktopAppPath = exe;
            status.DesktopAppInstalled = !string.IsNullOrEmpty(exe);
            if (status.DesktopAppInstalled)
            {
                status.DesktopAppVersion = ReadInstalledVersion(exe);
                List<int> pids = FindDesktopPids(exe);
                status.DesktopAppRunning = pids.Count > 0;
                status.SelfHostedInsideDesktopApp = DesktopProcessHelper.IsSelfHostedInside(pids);
            }

            status.SupportsBrowserLogin = status.DesktopAppInstalled;
            status.SupportsUsageQuery = true; // Session status & token expiry check (local, safe)

            try
            {
                byte[] live = ReadActiveCredentialBytes();
                if (live != null && live.Length > 0)
                {
                    ParsedCredential parsed = ParseAndValidateCredential(live);
                    status.ActiveDesktopCredentialFound = true;
                    status.ActiveDesktopIdentityKey = parsed.IdentityKey;
                    status.ActiveDesktopExternalId = parsed.ExternalAccountId;
                    status.ActiveDesktopEmail = parsed.Email;
                    status.ActiveDesktopCanonicalEmail = parsed.CanonicalEmail;
                    status.ActiveDesktopDisplayName = parsed.DisplayName;
                    status.ActiveDesktopAuthMethod = parsed.AuthMethod;
                    status.ActiveDesktopUserTier = parsed.UserTier;
                    status.ActiveDesktopPayloadBytes = parsed.NormalizedRawBytes.Length;
                }
            }
            catch
            {
                status.ActiveDesktopCredentialFound = false;
            }

            return status;
        }

        public byte[] ReadActiveCredentialBytes()
        {
            if (string.IsNullOrEmpty(_authFilePath) || !File.Exists(_authFilePath))
            {
                return null;
            }
            SecureVault.AssertNoReparsePoint(_authFilePath);
            byte[] raw = File.ReadAllBytes(_authFilePath);
            return (raw == null || raw.Length == 0) ? null : raw;
        }

        public void WriteActiveCredentialBytes(byte[] rawBytes)
        {
            // Strictly validate & decrypt against Local State BEFORE writing to Qoder's live auth.v1.dat
            ParsedCredential parsed = ParseAndValidateCredential(rawBytes);
            SecureVault.WriteAtomicBytes(_authFilePath, parsed.NormalizedRawBytes);
        }

        public void ClearActiveCredential()
        {
            if (File.Exists(_authFilePath))
            {
                SecureVault.SecureDeleteFile(_authFilePath);
            }
        }

        public ParsedCredential ParseAndValidateCredential(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
            {
                throw new InvalidOperationException("Qoder auth.v1.dat payload is empty.");
            }

            string jsonText;
            byte[] bytesToStore = rawBytes;

            if (QoderSafeStorage.IsV10Blob(rawBytes))
            {
                byte[] aesKey = QoderSafeStorage.ReadOsCryptKey(_localStatePath);
                try
                {
                    jsonText = QoderSafeStorage.DecryptV10String(aesKey, rawBytes);
                }
                finally
                {
                    SecureVault.ZeroBytes(aesKey);
                }
            }
            else
            {
                throw new InvalidOperationException("Qoder credential must be an Electron safeStorage v10 auth.v1.dat file.");
            }

            Dictionary<string, object> root = JsonCodec.DeserializeObject(jsonText);
            if (root == null)
            {
                throw new InvalidOperationException("Decrypted Qoder auth.v1.dat is not valid JSON.");
            }

            double schemaVer = JsonCodec.GetDouble(root, "schemaVersion", 0);
            if ((int)schemaVer != 1)
            {
                throw new InvalidOperationException("Unsupported Qoder auth.v1.dat schemaVersion.");
            }

            string token = JsonCodec.GetString(root, "token");
            string refreshToken = JsonCodec.GetString(root, "refreshToken");
            string expiresAt = JsonCodec.GetString(root, "expiresAt") ?? string.Empty;
            string tokenType = JsonCodec.GetString(root, "tokenType") ?? "jobToken";
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("Qoder auth.v1.dat is missing 'token'.");
            }

            Dictionary<string, object> user = JsonCodec.GetObject(root, "user");
            if (user == null)
            {
                throw new InvalidOperationException("Qoder auth.v1.dat is missing 'user' metadata.");
            }

            string userId = JsonCodec.GetString(user, "id") ?? string.Empty;
            string email = JsonCodec.GetString(user, "email") ?? string.Empty;
            string name = JsonCodec.GetString(user, "name") ?? string.Empty;
            string phone = JsonCodec.GetString(user, "phone") ?? string.Empty;

            if (string.IsNullOrWhiteSpace(userId))
            {
                throw new InvalidOperationException("Qoder auth.v1.dat is missing user.id.");
            }

            string displayEmail = !string.IsNullOrWhiteSpace(email)
                ? email.Trim()
                : (!string.IsNullOrWhiteSpace(phone) ? phone.Trim() : (!string.IsNullOrWhiteSpace(name) ? name.Trim() : userId.Trim()));

            string canonicalEmail = displayEmail.ToLowerInvariant();
            string cleanUserId = userId.Trim().ToLowerInvariant();

            ParsedCredential parsed = new ParsedCredential();
            parsed.IdentityKey = cleanUserId;
            parsed.ExternalAccountId = cleanUserId;
            parsed.Email = displayEmail;
            parsed.CanonicalEmail = canonicalEmail;
            parsed.DisplayName = name.Trim();
            parsed.AuthMethod = tokenType;
            parsed.UserTier = string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();
            parsed.ExpiresAtUtc = expiresAt;
            parsed.HasRefreshToken = !string.IsNullOrWhiteSpace(refreshToken);
            parsed.NormalizedRawBytes = (byte[])bytesToStore.Clone();
            return parsed;
        }

        public Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus)
        {
            string exe = FindDesktopExecutable();
            return DesktopProcessHelper.CloseProcessesAsync(
                "Qoder Desktop",
                delegate { return FindDesktopPids(exe); },
                ct,
                onStatus);
        }

        public void LaunchDesktopApp()
        {
            string exe = FindDesktopExecutable();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                throw new InvalidOperationException("Qoder Desktop App executable was not found.");
            }

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            psi.UseShellExecute = true;
            Process.Start(psi);
        }

        /// <summary>
        /// Safely guides the user through Qoder Desktop's official native Sign-In screen:
        /// backs up current auth.v1.dat -> closes Qoder -> clears auth.v1.dat -> launches Qoder ->
        /// waits for the user to complete sign-in and write a fresh auth.v1.dat -> returns new bytes.
        /// If cancelled or timed out, immediately restores the backed-up auth.v1.dat!
        /// </summary>
        public async Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus)
        {
            string exe = FindDesktopExecutable();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                throw new InvalidOperationException("Qoder Desktop App was not found.");
            }

            byte[] backupLive = ReadActiveCredentialBytes();
            string previousIdentity = string.Empty;
            if (backupLive != null && backupLive.Length > 0)
            {
                try { previousIdentity = ParseAndValidateCredential(backupLive).IdentityKey; } catch { }
            }

            bool restoredOrCompleted = false;
            try
            {
                await CloseDesktopAppAsync(ct, onStatus).ConfigureAwait(false);
                ClearActiveCredential();

                if (onStatus != null)
                {
                    onStatus("Qoder Desktop is opening — please sign in to your new Qoder account (click Cancel to restore previous account)...");
                }

                LaunchDesktopApp();

                DateTime deadline = DateTime.UtcNow.AddMinutes(5);
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(700, ct).ConfigureAwait(false);

                    if (!File.Exists(_authFilePath)) continue;
                    try
                    {
                        byte[] candidate = ReadActiveCredentialBytes();
                        if (candidate == null || candidate.Length == 0) continue;
                        ParsedCredential parsed = ParseAndValidateCredential(candidate);
                        // Accept as soon as a valid auth.v1.dat is written by Qoder!
                        if (!string.IsNullOrEmpty(parsed.IdentityKey))
                        {
                            restoredOrCompleted = true;
                            return parsed.NormalizedRawBytes;
                        }
                    }
                    catch
                    {
                        // Qoder may still be writing auth.v1.dat; wait for next poll.
                    }
                }

                throw new TimeoutException("Timed out waiting for Qoder Desktop sign-in.");
            }
            finally
            {
                if (!restoredOrCompleted && backupLive != null && backupLive.Length > 0)
                {
                    try
                    {
                        CloseDesktopAppAsync(CancellationToken.None, null).GetAwaiter().GetResult();
                        // Remove stale auth.v1.lock if Qoder left one behind during cancel
                        string lockPath = Path.Combine(_userDataDir, "auth.v1.lock");
                        if (File.Exists(lockPath)) { try { File.Delete(lockPath); } catch { } }
                        WriteActiveCredentialBytes(backupLive);
                        LaunchDesktopApp();
                    }
                    catch { }
                }
                SecureVault.ZeroBytes(backupLive);
            }
        }

        /// <summary>
        /// Safely inspects Qoder's local auth.v1.dat session status & expiry locally (zero unofficial network calls).
        /// </summary>
        public Task<UsageSnapshot> FetchUsageAsync(
            byte[] rawCredentialBytes,
            string expectedIdentityKey,
            CancellationToken ct,
            Action<byte[]> onRefreshedCredential)
        {
            UsageSnapshot snap = new UsageSnapshot();
            try
            {
                ParsedCredential parsed = ParseAndValidateCredential(rawCredentialBytes);
                snap.Status = "info";
                snap.FetchedAtUtc = DateTimeOffset.UtcNow;

                DateTimeOffset exp;
                if (!string.IsNullOrWhiteSpace(parsed.ExpiresAtUtc) &&
                    DateTimeOffset.TryParse(parsed.ExpiresAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out exp))
                {
                    TimeSpan remaining = exp - DateTimeOffset.UtcNow;
                    if (remaining.TotalMinutes <= 0)
                    {
                        snap.InfoLine = "Session token expired · refresh on next Qoder launch";
                    }
                    else if (remaining.TotalDays >= 1)
                    {
                        snap.InfoLine = string.Format("Session valid · {0}d left ({1})", (int)Math.Ceiling(remaining.TotalDays), exp.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        snap.InfoLine = string.Format("Session valid · {0}h left", Math.Max(1, (int)Math.Ceiling(remaining.TotalHours)));
                    }
                }
                else
                {
                    snap.InfoLine = "Session ready · 1-click switch";
                }
            }
            catch (Exception ex)
            {
                snap.Status = "error";
                snap.ErrorMessage = ex.Message;
            }
            return Task.FromResult(snap);
        }

        public string FindDesktopExecutable()
        {
            if (!string.IsNullOrWhiteSpace(_desktopExeOverride) && File.Exists(_desktopExeOverride))
            {
                return Path.GetFullPath(_desktopExeOverride);
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates = new[]
            {
                Path.Combine(local, "Programs", "Qoder", "Qoder.exe"),
                Path.Combine(local, "Programs", "qoder", "Qoder.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Qoder", "Qoder.exe")
            };

            foreach (string c in candidates)
            {
                if (File.Exists(c)) return Path.GetFullPath(c);
            }

            return string.Empty;
        }

        private static string ReadInstalledVersion(string exePath)
        {
            try
            {
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
                {
                    return fvi.ProductVersion.Trim();
                }
            }
            catch { }
            return string.Empty;
        }

        private static List<int> FindDesktopPids(string exePath)
        {
            string dir = string.IsNullOrEmpty(exePath) ? string.Empty : Path.GetDirectoryName(exePath);
            return DesktopProcessHelper.FindMatchingProcessIds(dir, QoderProcessNames, new[] { "Qoder.exe" });
        }
    }
}
