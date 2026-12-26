using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Win32;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Full OpenAI Codex Desktop App provider:
    /// - Reads & atomically writes %USERPROFILE%\.codex\auth.json
    /// - Detects Windows Store MSIX (OpenAI.Codex) & standalone installs
    /// - Cleanly stops Codex Desktop processes (ChatGPT.exe / Codex.exe / codex.exe) before swapping,
    ///   and relaunches via explorer.exe shell:AppsFolder\<AUMID> (or direct exe)
    /// - Runs isolated codex.exe app-server --stdio (with CODEX_HOME outside %TEMP%) for
    ///   1-click browser ChatGPT OAuth sign-in and live 5h + Weekly rate-limit bars
    /// </summary>
    public sealed class CodexDesktopProvider : IAgentProvider
    {
        private sealed class CodexInstallInfo
        {
            public bool Installed;
            public string InstallDir = string.Empty;
            public string DesktopExe = string.Empty;
            public string AppUserModelId = string.Empty;
            public string CodexCliExe = string.Empty;
            public string Version = string.Empty;
        }

        private static readonly string[] CodexProcessNames = new[]
        {
            "ChatGPT.exe",
            "Codex.exe",
            "codex.exe",
            "codex-code-mode-host.exe",
            "codex-command-runner.exe"
        };

        private readonly string _authJsonPath;
        private readonly string _isolatedTmpRoot;
        private CodexInstallInfo _cachedInstall;
        private DateTime _installCachedAtUtc = DateTime.MinValue;

        public CodexDesktopProvider()
            : this(null, null)
        {
        }

        public CodexDesktopProvider(string authJsonPathOverride, string isolatedTmpRootOverride)
        {
            if (!string.IsNullOrWhiteSpace(authJsonPathOverride))
            {
                _authJsonPath = Path.GetFullPath(authJsonPathOverride);
            }
            else
            {
                string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrWhiteSpace(codexHome))
                {
                    codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                }
                _authJsonPath = Path.Combine(codexHome, "auth.json");
            }

            if (!string.IsNullOrWhiteSpace(isolatedTmpRootOverride))
            {
                _isolatedTmpRoot = Path.GetFullPath(isolatedTmpRootOverride);
            }
            else
            {
                _isolatedTmpRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AntigravityAccountSwitcher",
                    "tmp");
            }
        }

        public string Id { get { return CodexCredential.ProviderId; } }
        public string DisplayName { get { return "Codex Desktop"; } }
        public string ShortName { get { return "Codex"; } }
        public string ShortTag { get { return "CX"; } }
        public string Description { get { return "OpenAI Codex Desktop App (~/.codex/auth.json) 1-click account switching & live rate limits."; } }
        public bool IsImplemented { get { return true; } }
        public bool SupportsCliIsolation { get { return false; } }
        public bool RequiresLiveSessionForLogin { get { return false; } }
        public string TargetCredentialName { get { return "~/.codex/auth.json"; } }
        public string WatchFilePath { get { return _authJsonPath; } }

        public ProviderEnvironmentStatus DetectEnvironment()
        {
            ProviderEnvironmentStatus status = new ProviderEnvironmentStatus();
            status.ProviderId = Id;
            status.ProviderDisplayName = DisplayName;

            CodexInstallInfo info = GetInstallInfo(false);
            status.DesktopAppInstalled = info.Installed;
            status.DesktopAppPath = !string.IsNullOrEmpty(info.DesktopExe) ? info.DesktopExe : info.InstallDir;
            status.DesktopAppVersion = info.Version;

            List<int> pids = FindDesktopPids(info);
            status.DesktopAppRunning = pids.Count > 0;
            status.SelfHostedInsideDesktopApp = DesktopProcessHelper.IsSelfHostedInside(pids);

            status.CliInstalled = !string.IsNullOrEmpty(info.CodexCliExe) && File.Exists(info.CodexCliExe);
            status.CliPath = info.CodexCliExe;
            status.SupportsBrowserLogin = status.CliInstalled;
            status.SupportsUsageQuery = status.CliInstalled;

            try
            {
                byte[] live = ReadActiveCredentialBytes();
                if (live != null && live.Length > 0)
                {
                    ParsedCredential parsed = CodexCredential.ParseAndValidate(live);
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
            if (string.IsNullOrEmpty(_authJsonPath) || !File.Exists(_authJsonPath))
            {
                return null;
            }
            SecureVault.AssertNoReparsePoint(_authJsonPath);
            byte[] raw = File.ReadAllBytes(_authJsonPath);
            return (raw == null || raw.Length == 0) ? null : raw;
        }

        public void WriteActiveCredentialBytes(byte[] rawBytes)
        {
            ParsedCredential parsed = CodexCredential.ParseAndValidate(rawBytes);
            SecureVault.WriteAtomicBytes(_authJsonPath, parsed.NormalizedRawBytes);
        }

        public void ClearActiveCredential()
        {
            if (File.Exists(_authJsonPath))
            {
                SecureVault.SecureDeleteFile(_authJsonPath);
            }
        }

        public ParsedCredential ParseAndValidateCredential(byte[] rawBytes)
        {
            return CodexCredential.ParseAndValidate(rawBytes);
        }

        public Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus)
        {
            CodexInstallInfo info = GetInstallInfo(true);
            return DesktopProcessHelper.CloseProcessesAsync(
                "Codex Desktop",
                delegate { return FindDesktopPids(info); },
                ct,
                onStatus);
        }

        public void LaunchDesktopApp()
        {
            CodexInstallInfo info = GetInstallInfo(false);
            if (!info.Installed)
            {
                throw new InvalidOperationException("Codex Desktop was not found. Install Codex Desktop first.");
            }

            if (!string.IsNullOrEmpty(info.AppUserModelId))
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "explorer.exe";
                psi.Arguments = "shell:AppsFolder\\" + info.AppUserModelId;
                psi.UseShellExecute = true;
                Process.Start(psi);
                return;
            }

            if (!string.IsNullOrEmpty(info.DesktopExe) && File.Exists(info.DesktopExe))
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = info.DesktopExe;
                psi.WorkingDirectory = Path.GetDirectoryName(info.DesktopExe);
                psi.UseShellExecute = true;
                Process.Start(psi);
                return;
            }

            throw new InvalidOperationException("Codex Desktop launch target could not be resolved.");
        }

        /// <summary>
        /// Runs isolated `codex.exe -c cli_auth_credentials_store="file" app-server --stdio`
        /// and sends `account/login/start` (`type: "chatgpt"`). Opens the returned authUrl in the
        /// default browser, surfaces it in the UI, waits for `account/login/completed`, and returns
        /// the newly created auth.json bytes without ever touching the user's live ~/.codex/auth.json.
        /// </summary>
        public Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus)
        {
            return Task.Run(delegate
            {
                CodexInstallInfo info = GetInstallInfo(false);
                if (string.IsNullOrEmpty(info.CodexCliExe) || !File.Exists(info.CodexCliExe))
                {
                    throw new InvalidOperationException(
                        "Codex runtime (codex.exe) was not found. Install Codex Desktop or sign in inside Codex Desktop and click 'Register Current Account'.");
                }

                SecureVault.EnsureSafeDirectory(_isolatedTmpRoot);
                string isolatedHome = Path.Combine(_isolatedTmpRoot, "codex-login-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(isolatedHome);

                try
                {
                    if (onStatus != null) onStatus("Starting isolated ChatGPT sign-in for Codex...");

                    ProcessStartInfo psi = BuildAppServerStartInfo(info.CodexCliExe, isolatedHome);
                    using (Process proc = Process.Start(psi))
                    {
                        if (proc == null)
                        {
                            throw new InvalidOperationException("Failed to start codex.exe app-server.");
                        }

                        string authUrl = string.Empty;
                        bool loginCompleted = false;
                        string loginError = string.Empty;
                        ManualResetEventSlim completedEv = new ManualResetEventSlim(false);

                        proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                        {
                            if (string.IsNullOrWhiteSpace(e.Data)) return;
                            try
                            {
                                Dictionary<string, object> msg = JsonCodec.DeserializeObject(e.Data);
                                if (msg == null) return;

                                // Response to id:2 (account/login/start)
                                object idObj;
                                if (msg.TryGetValue("id", out idObj) && Convert.ToString(idObj) == "2")
                                {
                                    Dictionary<string, object> errObj = JsonCodec.GetObject(msg, "error");
                                    if (errObj != null)
                                    {
                                        loginError = JsonCodec.GetString(errObj, "message") ?? "Codex login start failed.";
                                        completedEv.Set();
                                        return;
                                    }

                                    Dictionary<string, object> resObj = JsonCodec.GetObject(msg, "result");
                                    string url = JsonCodec.GetString(resObj, "authUrl") ?? JsonCodec.GetString(resObj, "url");
                                    if (!string.IsNullOrWhiteSpace(url))
                                    {
                                        authUrl = url.Trim();
                                        if (onLoginUrl != null) onLoginUrl(authUrl);
                                        if (onStatus != null) onStatus("A browser window opened for ChatGPT sign-in...");
                                        try
                                        {
                                            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
                                        }
                                        catch { }
                                    }
                                    return;
                                }

                                // Notification account/login/completed
                                string method = JsonCodec.GetString(msg, "method");
                                if (string.Equals(method, "account/login/completed", StringComparison.OrdinalIgnoreCase))
                                {
                                    Dictionary<string, object> p = JsonCodec.GetObject(msg, "params");
                                    bool ok = JsonCodec.GetBool(p, "success", true);
                                    string err = JsonCodec.GetString(p, "error");
                                    if (!ok || !string.IsNullOrWhiteSpace(err))
                                    {
                                        loginError = !string.IsNullOrWhiteSpace(err) ? err : "Codex sign-in did not succeed.";
                                    }
                                    else
                                    {
                                        loginCompleted = true;
                                    }
                                    completedEv.Set();
                                }
                            }
                            catch { }
                        };

                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();

                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"agyswitch\",\"version\":\"1.0.0\"}}}");
                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}");
                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/login/start\",\"params\":{\"type\":\"chatgpt\",\"useHostedLoginSuccessPage\":true,\"appBrand\":\"codex\"}}");
                        proc.StandardInput.Flush();

                        DateTime deadline = DateTime.UtcNow.AddMinutes(5);
                        while (!completedEv.Wait(200))
                        {
                            if (ct.IsCancellationRequested)
                            {
                                TryKill(proc);
                                ct.ThrowIfCancellationRequested();
                            }
                            if (proc.HasExited)
                            {
                                break;
                            }
                            if (DateTime.UtcNow >= deadline)
                            {
                                TryKill(proc);
                                throw new TimeoutException("Codex ChatGPT sign-in timed out after 5 minutes.");
                            }
                        }

                        TryKill(proc);

                        if (!string.IsNullOrEmpty(loginError))
                        {
                            throw new InvalidOperationException("Codex login failed: " + loginError);
                        }

                        string isolatedAuthPath = Path.Combine(isolatedHome, "auth.json");
                        if (!File.Exists(isolatedAuthPath))
                        {
                            throw new InvalidOperationException(loginCompleted
                                ? "Codex completed login, but did not write auth.json."
                                : "Codex sign-in ended before completing.");
                        }

                        byte[] raw = File.ReadAllBytes(isolatedAuthPath);
                        ParsedCredential parsed = CodexCredential.ParseAndValidate(raw);
                        return parsed.NormalizedRawBytes;
                    }
                }
                finally
                {
                    SecureVault.SecureDeleteDirectory(isolatedHome);
                }
            }, ct);
        }

        /// <summary>
        /// Queries live 5h & Weekly Codex rate limits via isolated `codex.exe app-server --stdio`
        /// (`account/rateLimits/read`), and syncs back any refreshed auth.json.
        /// </summary>
        public Task<UsageSnapshot> FetchUsageAsync(
            byte[] rawCredentialBytes,
            string expectedIdentityKey,
            CancellationToken ct,
            Action<byte[]> onRefreshedCredential)
        {
            return Task.Run(delegate
            {
                CodexInstallInfo info = GetInstallInfo(false);
                if (string.IsNullOrEmpty(info.CodexCliExe) || !File.Exists(info.CodexCliExe))
                {
                    UsageSnapshot unavailable = new UsageSnapshot();
                    unavailable.Status = "error";
                    unavailable.ErrorMessage = "Codex Desktop runtime (codex.exe) not found.";
                    return unavailable;
                }

                ParsedCredential validated = CodexCredential.ParseAndValidate(rawCredentialBytes);
                SecureVault.EnsureSafeDirectory(_isolatedTmpRoot);
                string isolatedHome = Path.Combine(_isolatedTmpRoot, "codex-usage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(isolatedHome);
                string isolatedAuthPath = Path.Combine(isolatedHome, "auth.json");

                try
                {
                    File.WriteAllBytes(isolatedAuthPath, validated.NormalizedRawBytes);

                    ProcessStartInfo psi = BuildAppServerStartInfo(info.CodexCliExe, isolatedHome);
                    using (Process proc = Process.Start(psi))
                    {
                        if (proc == null)
                        {
                            return MakeUsageError("Could not start codex.exe app-server.");
                        }

                        string responseLine = null;
                        ManualResetEventSlim doneEv = new ManualResetEventSlim(false);

                        proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                        {
                            if (string.IsNullOrWhiteSpace(e.Data)) return;
                            if (Regex.IsMatch(e.Data, @"""id""\s*:\s*2\b"))
                            {
                                responseLine = e.Data;
                                doneEv.Set();
                            }
                        };

                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();

                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"agyswitch\",\"version\":\"1.0.0\"}}}");
                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}");
                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{}}");
                        proc.StandardInput.Flush();

                        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                        while (!doneEv.Wait(150))
                        {
                            if (ct.IsCancellationRequested)
                            {
                                TryKill(proc);
                                ct.ThrowIfCancellationRequested();
                            }
                            if (proc.HasExited || DateTime.UtcNow >= deadline)
                            {
                                break;
                            }
                        }

                        TryKill(proc);

                        // Sync back refreshed auth.json if codex refreshed the access token.
                        if (onRefreshedCredential != null && File.Exists(isolatedAuthPath))
                        {
                            try
                            {
                                byte[] after = File.ReadAllBytes(isolatedAuthPath);
                                if (!BytesEqual(after, validated.NormalizedRawBytes))
                                {
                                    ParsedCredential updated = CodexCredential.ParseAndValidate(after);
                                    if (string.IsNullOrEmpty(expectedIdentityKey) ||
                                        string.Equals(updated.IdentityKey, expectedIdentityKey, StringComparison.OrdinalIgnoreCase))
                                    {
                                        onRefreshedCredential(updated.NormalizedRawBytes);
                                    }
                                }
                            }
                            catch { }
                        }

                        if (string.IsNullOrWhiteSpace(responseLine))
                        {
                            return MakeUsageError("Codex quota request timed out.");
                        }

                        return ParseRateLimitsResponse(responseLine);
                    }
                }
                finally
                {
                    SecureVault.SecureDeleteDirectory(isolatedHome);
                }
            }, ct);
        }

        public static UsageSnapshot ParseRateLimitsResponse(string jsonRpcLine)
        {
            Dictionary<string, object> root = JsonCodec.DeserializeObject(jsonRpcLine);
            if (root == null)
            {
                return MakeUsageError("Malformed Codex rate-limit JSON.");
            }

            Dictionary<string, object> errObj = JsonCodec.GetObject(root, "error");
            if (errObj != null)
            {
                return MakeUsageError(JsonCodec.GetString(errObj, "message") ?? "Codex rate-limit error.");
            }

            Dictionary<string, object> result = JsonCodec.GetObject(root, "result");
            Dictionary<string, object> limits = JsonCodec.GetObject(result, "rateLimits");
            if (limits == null)
            {
                return MakeUsageError("Codex did not return rateLimits.");
            }

            QuotaGroup group = new QuotaGroup();
            group.Name = "Codex";
            group.ShortName = "Codex";

            Dictionary<string, object> primary = JsonCodec.GetObject(limits, "primary");
            Dictionary<string, object> secondary = JsonCodec.GetObject(limits, "secondary");

            if (primary != null)
            {
                QuotaBucket b = ParseWindowBucket("codex-primary", primary);
                if (b.Window == "weekly") group.Weekly = b;
                else group.FiveHour = b;
            }
            if (secondary != null)
            {
                QuotaBucket b = ParseWindowBucket("codex-secondary", secondary);
                if (b.Window == "5h" && group.FiveHour == null) group.FiveHour = b;
                else group.Weekly = b;
            }

            if (group.FiveHour == null && group.Weekly == null)
            {
                return MakeUsageError("No usable Codex quota windows returned.");
            }

            UsageSnapshot snap = new UsageSnapshot();
            snap.Status = "ok";
            snap.PlanType = CodexCredential.FormatPlanLabel(JsonCodec.GetString(limits, "planType"));
            snap.FetchedAtUtc = DateTimeOffset.UtcNow;
            snap.Groups.Add(group);
            return snap;
        }

        private static QuotaBucket ParseWindowBucket(string id, Dictionary<string, object> win)
        {
            double usedPercent = JsonCodec.GetDouble(win, "usedPercent", 0.0);
            double remainingFraction = Math.Max(0.0, Math.Min(1.0, (100.0 - usedPercent) / 100.0));
            double mins = JsonCodec.GetDouble(win, "windowDurationMins", 300.0);
            double resetsEpoch = JsonCodec.GetDouble(win, "resetsAt", 0.0);

            string resetIso = string.Empty;
            if (resetsEpoch > 1000000000.0)
            {
                DateTimeOffset dto = DateTimeOffset.FromUnixTimeSeconds((long)Math.Round(resetsEpoch));
                resetIso = dto.ToString("O");
            }

            QuotaBucket b = new QuotaBucket();
            b.Id = id;
            b.Window = mins >= 1440.0 ? "weekly" : "5h";
            b.Name = b.Window == "weekly" ? "Weekly" : "5h";
            b.RemainingFraction = remainingFraction;
            b.ResetTimeUtc = resetIso;
            return b;
        }

        private CodexInstallInfo GetInstallInfo(bool forceRefresh)
        {
            if (!forceRefresh && _cachedInstall != null && (DateTime.UtcNow - _installCachedAtUtc) < TimeSpan.FromMinutes(2))
            {
                return _cachedInstall;
            }

            CodexInstallInfo info = ProbeInstallInfo();
            _cachedInstall = info;
            _installCachedAtUtc = DateTime.UtcNow;
            return info;
        }

        private static CodexInstallInfo ProbeInstallInfo()
        {
            CodexInstallInfo info = new CodexInstallInfo();

            // 1. Instant (<3 ms) Windows Registry AppModel MSIX lookup for OpenAI.Codex (no PowerShell freeze!)
            TryProbeMsixFromRegistry(info);

            // 2. Fallback standalone install paths
            if (!info.Installed)
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string[] candidates = new[]
                {
                    Path.Combine(local, "Programs", "Codex", "Codex.exe"),
                    Path.Combine(local, "OpenAI", "Codex", "Codex.exe")
                };
                foreach (string exe in candidates)
                {
                    if (File.Exists(exe))
                    {
                        info.Installed = true;
                        info.DesktopExe = exe;
                        info.InstallDir = Path.GetDirectoryName(exe);
                        try { info.Version = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? string.Empty; } catch { }
                        break;
                    }
                }
            }

            // 3. Locate bundled codex.exe or PATH codex.exe
            if (!string.IsNullOrEmpty(info.InstallDir))
            {
                string[] cliCandidates = new[]
                {
                    Path.Combine(info.InstallDir, "app", "resources", "codex.exe"),
                    Path.Combine(info.InstallDir, "resources", "codex.exe"),
                    Path.Combine(info.InstallDir, "codex.exe")
                };
                foreach (string c in cliCandidates)
                {
                    if (File.Exists(c))
                    {
                        info.CodexCliExe = c;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(info.CodexCliExe))
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                foreach (string d in pathEnv.Split(';'))
                {
                    if (string.IsNullOrWhiteSpace(d)) continue;
                    try
                    {
                        string c = Path.Combine(d.Trim(), "codex.exe");
                        if (File.Exists(c)) { info.CodexCliExe = c; break; }
                    }
                    catch { }
                }
            }

            return info;
        }

        private static void TryProbeMsixFromRegistry(CodexInstallInfo info)
        {
            const string packagesKeyPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(packagesKeyPath, false))
                {
                    if (root == null) return;
                    string bestRoot = string.Empty;
                    string bestFamily = string.Empty;
                    Version bestVer = null;
                    string bestVerStr = string.Empty;

                    foreach (string subName in root.GetSubKeyNames())
                    {
                        if (!subName.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)) continue;
                        // PackageFullName format: OpenAI.Codex_<version>_<arch>_<resourceId>_<publisherId>
                        string[] parts = subName.Split('_');
                        if (parts.Length < 4) continue;
                        string verStr = parts[1];
                        string publisherId = parts[parts.Length - 1];
                        string family = parts[0] + "_" + publisherId;

                        using (RegistryKey pkgKey = root.OpenSubKey(subName, false))
                        {
                            if (pkgKey == null) continue;
                            string pkgRoot = pkgKey.GetValue("PackageRootFolder") as string;
                            if (string.IsNullOrWhiteSpace(pkgRoot) || !Directory.Exists(pkgRoot)) continue;

                            Version parsedVer;
                            if (!Version.TryParse(verStr, out parsedVer)) parsedVer = new Version(0, 0);
                            if (bestVer == null || parsedVer > bestVer)
                            {
                                bestVer = parsedVer;
                                bestVerStr = verStr;
                                bestRoot = pkgRoot;
                                bestFamily = family;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(bestRoot))
                    {
                        info.Installed = true;
                        info.InstallDir = bestRoot;
                        info.Version = bestVerStr;
                        ReadAppxManifest(bestRoot, bestFamily, info);
                    }
                }
            }
            catch { }
        }

        private static void ReadAppxManifest(string installLocation, string familyName, CodexInstallInfo info)
        {
            string manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) return;
            try
            {
                XmlDocument doc = new XmlDocument();
                doc.Load(manifestPath);
                XmlNodeList apps = doc.GetElementsByTagName("Application");
                if (apps.Count > 0)
                {
                    XmlElement first = apps[0] as XmlElement;
                    if (first != null)
                    {
                        string appId = first.GetAttribute("Id");
                        string exeRel = first.GetAttribute("Executable");
                        if (!string.IsNullOrEmpty(familyName) && !string.IsNullOrEmpty(appId))
                        {
                            info.AppUserModelId = familyName + "!" + appId;
                        }
                        if (!string.IsNullOrEmpty(exeRel))
                        {
                            info.DesktopExe = Path.GetFullPath(Path.Combine(installLocation, exeRel.Replace('/', '\\')));
                        }
                    }
                }
            }
            catch { }
        }

        private static List<int> FindDesktopPids(CodexInstallInfo info)
        {
            return DesktopProcessHelper.FindMatchingProcessIds(
                info.InstallDir,
                CodexProcessNames,
                new[] { "Codex.exe" });
        }

        private static ProcessStartInfo BuildAppServerStartInfo(string codexExe, string isolatedHome)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = codexExe;
            psi.Arguments = "-c cli_auth_credentials_store=\"file\" app-server --stdio";
            psi.WorkingDirectory = isolatedHome;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.EnvironmentVariables["CODEX_HOME"] = isolatedHome;
            return psi;
        }

        private static UsageSnapshot MakeUsageError(string msg)
        {
            return new UsageSnapshot { Status = "error", ErrorMessage = msg ?? "Quota unavailable." };
        }

        private static void TryKill(Process p)
        {
            try { p.StandardInput.Close(); } catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
