using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Core;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Dedicated Antigravity Desktop App account provider.
    /// - Reads & writes Windows Credential Manager target "gemini:antigravity-unified" exclusively
    ///   (NEVER modifies agy CLI's separate legacy target "gemini:antigravity").
    /// - Cleanly stops Antigravity.exe + bundled language_server.exe before swapping credentials and relaunches immediately.
    /// - Uses isolated agy CLI subprocesses (AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1, isolated temp USERPROFILE)
    ///   strictly for adding a new account via Google OAuth in the browser and fetching live quota JSON,
    ///   without ever touching the active Desktop App or CLI credential stores.
    /// </summary>
    public sealed class AntigravityDesktopProvider : IAgentProvider
    {
        private static readonly Regex OAuthUrlRegex = new Regex(@"https://accounts\.google\.com/[^\s""'<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex GenericHttpsRegex = new Regex(@"https://[^\s""'<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly ICredentialBackend _credBackend;
        private readonly AntigravityDesktopController _desktop;
        private readonly string _cliOverride;

        private string _cachedCliVersion;
        private bool? _hasLoginSubcommand;
        private bool? _hasUsageSubcommand;

        public AntigravityDesktopProvider()
            : this(new WindowsCredentialManager(), new AntigravityDesktopController(), null)
        {
        }

        public AntigravityDesktopProvider(ICredentialBackend credBackend, AntigravityDesktopController desktop, string cliOverride)
        {
            _credBackend = credBackend ?? new WindowsCredentialManager();
            _desktop = desktop ?? new AntigravityDesktopController();
            _cliOverride = cliOverride;
        }

        public string Id { get { return AntigravityUnifiedCredential.ProviderId; } }
        public string DisplayName { get { return "Antigravity Desktop"; } }
        public string ShortName { get { return "Antigravity"; } }
        public string ShortTag { get { return "AG"; } }
        public string Description { get { return "Google Antigravity Desktop App (gemini:antigravity-unified) fast 1-click account switching."; } }
        public bool IsImplemented { get { return true; } }
        public bool SupportsCliIsolation { get { return true; } }
        public bool RequiresLiveSessionForLogin { get { return false; } }
        public string TargetCredentialName { get { return AntigravityUnifiedCredential.UnifiedWindowsTargetName; } }

        public ProviderEnvironmentStatus DetectEnvironment()
        {
            ProviderEnvironmentStatus status = new ProviderEnvironmentStatus();
            status.ProviderId = Id;
            status.ProviderDisplayName = DisplayName;

            string desktopExe = _desktop.FindDesktopExecutable();
            status.DesktopAppPath = desktopExe;
            status.DesktopAppInstalled = !string.IsNullOrEmpty(desktopExe);
            if (status.DesktopAppInstalled)
            {
                status.DesktopAppVersion = _desktop.ReadInstalledVersion(desktopExe);
                status.DesktopAppRunning = _desktop.IsDesktopAppRunning(desktopExe);
                status.SelfHostedInsideDesktopApp = _desktop.IsSelfHostedInsideDesktopApp(desktopExe);
            }

            string cliExe = LocateAgyCli();
            status.CliPath = cliExe;
            status.CliInstalled = !string.IsNullOrEmpty(cliExe);
            if (status.CliInstalled)
            {
                if (_cachedCliVersion == null)
                {
                    _cachedCliVersion = TryGetCliVersion(cliExe);
                }
                status.CliVersion = _cachedCliVersion;
                EnsureCliCapabilitiesCached(cliExe);
                status.SupportsBrowserLogin = _hasLoginSubcommand == true;
                status.SupportsUsageQuery = _hasUsageSubcommand == true;
            }

            status.CliIsolatedFromDesktop = CliIsolationManager.IsCliIsolated();

            try
            {
                byte[] active = ReadActiveCredentialBytes();
                if (active != null && active.Length > 0)
                {
                    ParsedCredential parsed = ParseAndValidateCredential(active);
                    status.ActiveDesktopCredentialFound = true;
                    status.ActiveDesktopIdentityKey = parsed.GetEffectiveIdentityKey();
                    status.ActiveDesktopEmail = parsed.Email;
                    status.ActiveDesktopCanonicalEmail = parsed.CanonicalEmail;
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
            byte[] raw = _credBackend.Read(AntigravityUnifiedCredential.UnifiedWindowsTargetName);
            if (raw == null || raw.Length == 0)
            {
                return null;
            }
            return AntigravityUnifiedCredential.DecodeRawPayload(raw);
        }

        public void WriteActiveCredentialBytes(byte[] rawBytes)
        {
            ParsedCredential parsed = AntigravityUnifiedCredential.ParseAndValidate(rawBytes, true);
            byte[] payload = parsed.NormalizedRawBytes;

            if (payload.Length > AntigravityUnifiedCredential.MaxWinCredBytes)
            {
                throw new InvalidOperationException(string.Format(
                    "Antigravity Desktop credential ({0} bytes) exceeds Windows Credential Manager limit ({1} bytes).",
                    payload.Length,
                    AntigravityUnifiedCredential.MaxWinCredBytes));
            }

            _credBackend.Write(
                AntigravityUnifiedCredential.UnifiedWindowsTargetName,
                AntigravityUnifiedCredential.UnifiedWindowsUserName,
                payload);
        }

        public void ClearActiveCredential()
        {
            _credBackend.Delete(AntigravityUnifiedCredential.UnifiedWindowsTargetName);
        }

        public ParsedCredential ParseAndValidateCredential(byte[] rawBytes)
        {
            return AntigravityUnifiedCredential.ParseAndValidate(rawBytes, true);
        }

        public Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus)
        {
            string exe = _desktop.FindDesktopExecutable();
            return _desktop.CloseDesktopAppAsync(exe, ct, onStatus);
        }

        public void LaunchDesktopApp()
        {
            string exe = _desktop.FindDesktopExecutable();
            _desktop.LaunchDesktopApp(exe);
        }

        /// <summary>
        /// Opens Google OAuth in the user's default browser via an isolated agy login subprocess.
        /// Never modifies the active Windows Credential Manager entry (gemini:antigravity-unified or gemini:antigravity).
        /// </summary>
        public async Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus)
        {
            string cliExe = LocateAgyCli();
            if (string.IsNullOrEmpty(cliExe))
            {
                throw new InvalidOperationException(
                    "agy CLI was not found for browser sign-in. You can instead sign in inside Antigravity Desktop App and click 'Register Current Account'.");
            }

            EnsureCliCapabilitiesCached(cliExe);
            if (_hasLoginSubcommand != true)
            {
                throw new InvalidOperationException(
                    "Your installed agy CLI does not support 'agy login'. Run 'agy update' (v1.6+) or sign in inside Antigravity Desktop App and click 'Register Current Account'.");
            }

            string isolatedHome = Path.Combine(Path.GetTempPath(), "agy-desktop-login-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(isolatedHome);

            try
            {
                if (onStatus != null)
                {
                    onStatus("A browser window will open for Google sign-in...");
                }

                Dictionary<string, string> env = BuildIsolatedChildEnv(isolatedHome, true);
                bool urlReported = false;

                ProcessResult res = await RunHiddenProcessAsync(
                    cliExe,
                    "login",
                    isolatedHome,
                    env,
                    TimeSpan.FromMinutes(5),
                    ct,
                    delegate(string line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) return;
                        if (!urlReported && onLoginUrl != null)
                        {
                            Match m = OAuthUrlRegex.Match(line);
                            if (!m.Success) m = GenericHttpsRegex.Match(line);
                            if (m.Success)
                            {
                                urlReported = true;
                                onLoginUrl(m.Value.TrimEnd('.', ',', ')', ']'));
                            }
                        }
                    }).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                if (res.TimedOut)
                {
                    throw new TimeoutException("Google sign-in timed out after 5 minutes.");
                }

                string tokenPath = FindIsolatedTokenFile(isolatedHome);
                if (string.IsNullOrEmpty(tokenPath) || !File.Exists(tokenPath))
                {
                    string err = ExtractCleanError(res.StdOut, res.StdErr);
                    throw new InvalidOperationException(string.IsNullOrEmpty(err)
                        ? "Sign-in did not produce an OAuth token file."
                        : ("Sign-in failed: " + err));
                }

                byte[] tokenBytes = File.ReadAllBytes(tokenPath);
                ParsedCredential parsed = AntigravityUnifiedCredential.ParseAndValidate(tokenBytes, true);
                return parsed.NormalizedRawBytes;
            }
            finally
            {
                SecureVault.SecureDeleteDirectory(isolatedHome);
            }
        }

        /// <summary>
        /// Fetches live 5h + weekly quota for a saved account using an isolated agy usage --json subprocess.
        /// Never touches the live Desktop App or CLI Windows Credential Manager entries.
        /// </summary>
        public async Task<UsageSnapshot> FetchUsageAsync(
            byte[] rawCredentialBytes,
            string expectedEmail,
            CancellationToken ct,
            Action<byte[]> onRefreshedCredential)
        {
            string cliExe = LocateAgyCli();
            if (string.IsNullOrEmpty(cliExe))
            {
                UsageSnapshot unavailable = new UsageSnapshot();
                unavailable.Status = "error";
                unavailable.ErrorMessage = "Install agy CLI (v1.6+) for live quota bars.";
                return unavailable;
            }

            EnsureCliCapabilitiesCached(cliExe);
            if (_hasUsageSubcommand != true)
            {
                UsageSnapshot unavailable = new UsageSnapshot();
                unavailable.Status = "error";
                unavailable.ErrorMessage = "Update agy CLI to v1.6+ for live quota.";
                return unavailable;
            }

            ParsedCredential validated = AntigravityUnifiedCredential.ParseAndValidate(rawCredentialBytes, true);
            string expectedCanonical = AntigravityUnifiedCredential.CanonicalizeEmail(expectedEmail);

            string isolatedHome = Path.Combine(Path.GetTempPath(), "agy-desktop-usage-" + Guid.NewGuid().ToString("N"));
            string cliDir = Path.Combine(isolatedHome, ".gemini", "antigravity-cli");
            Directory.CreateDirectory(cliDir);
            string tokenPath = Path.Combine(cliDir, AntigravityUnifiedCredential.IsolatedTokenFileName);

            try
            {
                File.WriteAllBytes(tokenPath, validated.NormalizedRawBytes);

                Dictionary<string, string> env = BuildIsolatedChildEnv(isolatedHome, true);
                ProcessResult res = await RunHiddenProcessAsync(
                    cliExe,
                    "usage --json",
                    isolatedHome,
                    env,
                    TimeSpan.FromSeconds(30),
                    ct,
                    null).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                // Sync back refreshed OAuth token if agy refreshed access_token inside the isolated file.
                if (onRefreshedCredential != null && File.Exists(tokenPath))
                {
                    try
                    {
                        byte[] updatedBytes = File.ReadAllBytes(tokenPath);
                        if (!BytesEqual(updatedBytes, validated.NormalizedRawBytes))
                        {
                            ParsedCredential updatedParsed = AntigravityUnifiedCredential.ParseAndValidate(updatedBytes, true);
                            if (string.IsNullOrEmpty(expectedCanonical) ||
                                string.Equals(updatedParsed.CanonicalEmail, expectedCanonical, StringComparison.OrdinalIgnoreCase))
                            {
                                onRefreshedCredential(updatedParsed.NormalizedRawBytes);
                            }
                        }
                    }
                    catch { }
                }

                if (res.TimedOut)
                {
                    UsageSnapshot timeoutSnap = new UsageSnapshot();
                    timeoutSnap.Status = "error";
                    timeoutSnap.ErrorMessage = "Quota request timed out.";
                    return timeoutSnap;
                }

                if (res.ExitCode != 0)
                {
                    string err = ExtractCleanError(res.StdOut, res.StdErr);
                    UsageSnapshot errSnap = new UsageSnapshot();
                    errSnap.Status = "error";
                    errSnap.ErrorMessage = string.IsNullOrEmpty(err)
                        ? string.Format("Quota fetch exited with status {0}.", res.ExitCode)
                        : err;
                    return errSnap;
                }

                return ParseUsageJson(res.StdOut);
            }
            finally
            {
                SecureVault.SecureDeleteDirectory(isolatedHome);
            }
        }

        public static UsageSnapshot ParseUsageJson(string rawOutput)
        {
            UsageSnapshot snap = new UsageSnapshot();
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                snap.Status = "error";
                snap.ErrorMessage = "Empty usage response.";
                return snap;
            }

            string jsonText = ExtractJsonPayload(rawOutput);
            Dictionary<string, object> root = JsonCodec.DeserializeObject(jsonText);
            if (root == null)
            {
                snap.Status = "error";
                snap.ErrorMessage = "Malformed usage JSON.";
                return snap;
            }

            string topStatus = JsonCodec.GetString(root, "status");
            if (!string.IsNullOrEmpty(topStatus) &&
                !topStatus.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                !topStatus.Equals("ok", StringComparison.OrdinalIgnoreCase))
            {
                snap.Status = "error";
                snap.ErrorMessage = JsonCodec.GetString(root, "error") ?? ("Usage status: " + topStatus);
                return snap;
            }

            object[] groupsArray = null;
            Dictionary<string, object> commandObj = JsonCodec.GetObject(root, "command");
            if (commandObj != null)
            {
                Dictionary<string, object> dataObj = JsonCodec.GetObject(commandObj, "data");
                if (dataObj != null)
                {
                    groupsArray = JsonCodec.GetArray(dataObj, "groups");
                }
            }
            if (groupsArray == null)
            {
                groupsArray = JsonCodec.GetArray(root, "groups");
            }

            if (groupsArray == null || groupsArray.Length == 0)
            {
                snap.Status = "error";
                snap.ErrorMessage = "No quota groups returned.";
                return snap;
            }

            foreach (object item in groupsArray)
            {
                Dictionary<string, object> gDict = item as Dictionary<string, object>;
                if (gDict == null) continue;

                QuotaGroup group = new QuotaGroup();
                group.Name = JsonCodec.GetString(gDict, "name") ?? "Models";
                group.ShortName = ShortenGroupName(group.Name);
                group.Description = JsonCodec.GetString(gDict, "description") ?? string.Empty;

                object[] buckets = JsonCodec.GetArray(gDict, "buckets");
                if (buckets != null)
                {
                    foreach (object bObj in buckets)
                    {
                        Dictionary<string, object> bDict = bObj as Dictionary<string, object>;
                        if (bDict == null) continue;

                        QuotaBucket bucket = new QuotaBucket();
                        bucket.Id = JsonCodec.GetString(bDict, "id") ?? string.Empty;
                        bucket.Name = JsonCodec.GetString(bDict, "name") ?? string.Empty;
                        bucket.Window = (JsonCodec.GetString(bDict, "window") ?? string.Empty).ToLowerInvariant();
                        bucket.RemainingFraction = JsonCodec.GetDouble(bDict, "remaining_fraction", 0.0);
                        bucket.Disabled = JsonCodec.GetBool(bDict, "disabled", false);
                        bucket.ResetTimeUtc = JsonCodec.GetString(bDict, "reset_time") ?? string.Empty;
                        bucket.Description = JsonCodec.GetString(bDict, "description") ?? string.Empty;

                        if (bucket.Window == "5h" || bucket.Id.IndexOf("5h", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            group.FiveHour = bucket;
                        }
                        else if (bucket.Window == "weekly" || bucket.Id.IndexOf("weekly", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            group.Weekly = bucket;
                        }
                    }
                }

                if (group.FiveHour != null || group.Weekly != null)
                {
                    snap.Groups.Add(group);
                }
            }

            if (snap.Groups.Count == 0)
            {
                snap.Status = "error";
                snap.ErrorMessage = "No usable quota buckets returned.";
                return snap;
            }

            snap.Status = "ok";
            snap.FetchedAtUtc = DateTimeOffset.UtcNow;
            return snap;
        }

        private static string ShortenGroupName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "Models";
            if (fullName.IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0) return "Gemini";
            if (fullName.IndexOf("Claude", StringComparison.OrdinalIgnoreCase) >= 0 &&
                fullName.IndexOf("GPT", StringComparison.OrdinalIgnoreCase) >= 0) return "Claude & GPT";
            return fullName.Trim();
        }

        private static string ExtractJsonPayload(string text)
        {
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                return text.Substring(start, end - start + 1);
            }
            return text.Trim();
        }

        private static string FindIsolatedTokenFile(string isolatedHome)
        {
            string[] candidates = new[]
            {
                Path.Combine(isolatedHome, ".gemini", "antigravity-cli", AntigravityUnifiedCredential.IsolatedTokenFileName),
                Path.Combine(isolatedHome, ".gemini", "antigravity-cli", AntigravityUnifiedCredential.IsolatedUnifiedTokenFileName),
                Path.Combine(isolatedHome, ".gemini", "antigravity", AntigravityUnifiedCredential.IsolatedUnifiedTokenFileName),
                Path.Combine(isolatedHome, ".gemini", "antigravity", AntigravityUnifiedCredential.IsolatedTokenFileName),
                Path.Combine(isolatedHome, AntigravityUnifiedCredential.IsolatedUnifiedTokenFileName),
                Path.Combine(isolatedHome, AntigravityUnifiedCredential.IsolatedTokenFileName)
            };

            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return string.Empty;
        }

        private string LocateAgyCli()
        {
            if (!string.IsNullOrWhiteSpace(_cliOverride) && File.Exists(_cliOverride))
            {
                return _cliOverride;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates = new[]
            {
                Path.Combine(localAppData, "agy", "bin", "agy.exe"),
                Path.Combine(localAppData, "Programs", "agy", "agy.exe")
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string candidate = Path.Combine(dir.Trim(), "agy.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return string.Empty;
        }

        private static string TryGetCliVersion(string cliExe)
        {
            string stdOut;
            string stdErr;
            RunQuickProcess(cliExe, "--version", 5000, out stdOut, out stdErr);
            string combined = ((stdOut ?? string.Empty) + " " + (stdErr ?? string.Empty)).Trim();
            Match m = Regex.Match(combined, @"\b(\d+\.\d+\.\d+)\b");
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        private void EnsureCliCapabilitiesCached(string cliExe)
        {
            if (_hasLoginSubcommand.HasValue && _hasUsageSubcommand.HasValue) return;
            string stdOut;
            string stdErr;
            RunQuickProcess(cliExe, "--help", 5000, out stdOut, out stdErr);
            string combined = (stdOut ?? string.Empty) + "\n" + (stdErr ?? string.Empty);
            _hasLoginSubcommand = Regex.IsMatch(combined, @"(?m)^[ \t]{2,}login[ \t]+", RegexOptions.IgnoreCase);
            _hasUsageSubcommand = Regex.IsMatch(combined, @"(?m)^[ \t]{2,}usage[ \t]+", RegexOptions.IgnoreCase);
        }

        private static Dictionary<string, string> BuildIsolatedChildEnv(string isolatedHome, bool unified)
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string k = entry.Key as string;
                string v = entry.Value as string;
                if (string.IsNullOrEmpty(k)) continue;
                // Strip inherited Antigravity/Google auth or proxy overrides from host shell.
                if (k.StartsWith("AGY_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("ANTIGRAVITY_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("GEMINI_", StringComparison.OrdinalIgnoreCase) ||
                    k.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                env[k] = v ?? string.Empty;
            }

            env["USERPROFILE"] = isolatedHome;
            env["HOME"] = isolatedHome;
            env["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
            env["AGY_UNIFIED_LOGIN"] = unified ? "1" : "0";
            env["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            return env;
        }

        private static void RunQuickProcess(string exe, string args, int timeoutMs, out string stdOut, out string stdErr)
        {
            stdOut = string.Empty;
            stdErr = string.Empty;
            StringBuilder outBuf = new StringBuilder();
            StringBuilder errBuf = new StringBuilder();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                psi.EnvironmentVariables["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (outBuf) outBuf.AppendLine(e.Data); };
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (errBuf) errBuf.AppendLine(e.Data); };
                    if (!p.Start()) return;
                    try { p.StandardInput.Close(); } catch { }
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                    }
                    else
                    {
                        p.WaitForExit();
                    }
                    lock (outBuf) stdOut = outBuf.ToString();
                    lock (errBuf) stdErr = errBuf.ToString();
                }
            }
            catch { }
        }

        private sealed class ProcessResult
        {
            public int ExitCode;
            public bool TimedOut;
            public string StdOut;
            public string StdErr;
        }

        private static Task<ProcessResult> RunHiddenProcessAsync(
            string exe,
            string arguments,
            string workingDir,
            Dictionary<string, string> env,
            TimeSpan timeout,
            CancellationToken ct,
            Action<string> onLine)
        {
            return Task.Run(delegate
            {
                ProcessResult result = new ProcessResult();
                StringBuilder outBuf = new StringBuilder();
                StringBuilder errBuf = new StringBuilder();

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = arguments;
                psi.WorkingDirectory = workingDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;

                if (env != null)
                {
                    psi.EnvironmentVariables.Clear();
                    foreach (KeyValuePair<string, string> kv in env)
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value;
                    }
                }

                using (Process proc = new Process())
                {
                    proc.StartInfo = psi;
                    proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            lock (outBuf) outBuf.AppendLine(e.Data);
                            if (onLine != null) onLine(e.Data);
                        }
                    };
                    proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                        {
                            lock (errBuf) errBuf.AppendLine(e.Data);
                            if (onLine != null) onLine(e.Data);
                        }
                    };

                    if (!proc.Start())
                    {
                        throw new InvalidOperationException("Could not start " + Path.GetFileName(exe));
                    }

                    try { proc.StandardInput.Close(); } catch { }
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    DateTime deadline = DateTime.UtcNow.Add(timeout);
                    while (!proc.WaitForExit(150))
                    {
                        if (ct.IsCancellationRequested)
                        {
                            try { proc.Kill(); } catch { }
                            ct.ThrowIfCancellationRequested();
                        }
                        if (DateTime.UtcNow >= deadline)
                        {
                            result.TimedOut = true;
                            try { proc.Kill(); } catch { }
                            break;
                        }
                    }

                    if (!result.TimedOut)
                    {
                        proc.WaitForExit();
                        result.ExitCode = proc.ExitCode;
                    }
                    else
                    {
                        result.ExitCode = -1;
                    }

                    lock (outBuf) result.StdOut = outBuf.ToString();
                    lock (errBuf) result.StdErr = errBuf.ToString();
                }

                return result;
            }, ct);
        }

        private static string ExtractCleanError(string stdOut, string stdErr)
        {
            string combined = ((stdErr ?? string.Empty) + "\n" + (stdOut ?? string.Empty)).Trim();
            if (string.IsNullOrEmpty(combined)) return string.Empty;
            string[] lines = combined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim();
                if (line.Length > 0 && !line.StartsWith("{"))
                {
                    return line.Length > 200 ? line.Substring(0, 200) + "..." : line;
                }
            }
            return string.Empty;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }
    }
}
