using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Providers;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Core
{
    /// <summary>
    /// Thread-safe, multi-agent controller coordinating Antigravity Desktop, Codex Desktop, and Qoder Desktop:
    /// - Dedicated _stateLock prevents cross-thread List/Dictionary mutation races
    /// - Persistent non-secret usage cache (instant quota bars on startup)
    /// - Per-provider refresh locks with bounded parallelism (2 concurrent workers)
    /// - Debounced FileSystemWatchers detect external logins/logouts in real time
    /// - 1-click Smart Switch ("Best Quota"), single-account refresh, encrypted vault backup/restore
    /// </summary>
    public sealed class SwitcherController : IDisposable
    {
        private sealed class UsageCacheDocument
        {
            public int SchemaVersion { get; set; }
            public Dictionary<string, CachedUsageEntry> Entries { get; set; }
            public UsageCacheDocument()
            {
                SchemaVersion = 1;
                Entries = new Dictionary<string, CachedUsageEntry>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private sealed class CachedUsageEntry
        {
            public string Status { get; set; }
            public string InfoLine { get; set; }
            public string PlanType { get; set; }
            public string FetchedAtUtcIso { get; set; }
            public List<QuotaGroup> Groups { get; set; }
        }

        private readonly SecureVault _vault;
        private readonly ProviderRegistry _registry;
        private readonly object _stateLock = new object();
        private readonly SemaphoreSlim _mutationLock = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, SemaphoreSlim> _usageLocksByProvider = new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, UsageSnapshot> _usageByAccountId = new Dictionary<string, UsageSnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ProviderEnvironmentStatus> _envByProviderId = new Dictionary<string, ProviderEnvironmentStatus>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTimeOffset> _lastAutoRefreshByProvider = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly Dictionary<string, Timer> _debounceTimers = new Dictionary<string, Timer>(StringComparer.OrdinalIgnoreCase);

        private VaultIndexDocument _index;
        private AppSettings _settings;
        private string _selectedProviderId;

        private bool _isBusy;
        private bool _isAddingAccount;
        private string _busyMessage = string.Empty;
        private string _pendingLoginUrl = string.Empty;
        private string _errorMessage = string.Empty;
        private string _statusMessage = string.Empty;
        private CancellationTokenSource _addAccountCts;
        private string _lastLowUsageNotifiedKey = string.Empty;
        private bool _disposed;

        public event Action StateChanged;
        public event Action<string, string> LowUsageDetected;

        public SwitcherController(SecureVault vault, ProviderRegistry registry)
            : this(vault, registry, true)
        {
        }

        public SwitcherController(SecureVault vault, ProviderRegistry registry, bool enableFileWatchers)
        {
            _vault = vault ?? new SecureVault(null);
            _registry = registry ?? ProviderRegistry.CreateDefault();
            _index = LoadIndex();
            _settings = LoadSettings();
            LoadUsageCacheIntoMemory();

            foreach (IAgentProvider p in _registry.Implemented)
            {
                _usageLocksByProvider[p.Id] = new SemaphoreSlim(1, 1);
            }

            IAgentProvider initial = _registry.GetById(_settings.LastSelectedProviderId);
            if (initial == null || !initial.IsImplemented)
            {
                initial = _registry.Primary;
            }
            _selectedProviderId = initial.Id;

            if (enableFileWatchers)
            {
                SetupFileWatchers();
            }

            // Fast synchronous initial environment snapshot (now <10ms total with Registry MSIX lookup)
            RefreshAllEnvironmentsInternal();
        }

        public SecureVault Vault { get { return _vault; } }
        public ProviderRegistry Registry { get { return _registry; } }

        public AppSettings Settings
        {
            get { lock (_stateLock) { return CloneSettings(_settings); } }
        }

        public IAgentProvider ActiveProvider
        {
            get
            {
                string id;
                lock (_stateLock) { id = _selectedProviderId; }
                return _registry.GetById(id) ?? _registry.Primary;
            }
        }

        public void SelectProvider(string providerId)
        {
            IAgentProvider target = _registry.GetById(providerId);
            if (target == null || !target.IsImplemented) return;

            bool changed = false;
            lock (_stateLock)
            {
                if (!string.Equals(_selectedProviderId, target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedProviderId = target.Id;
                    _settings.LastSelectedProviderId = target.Id;
                    _errorMessage = string.Empty;
                    _statusMessage = string.Empty;
                    SaveSettingsLocked(_settings);
                    changed = true;
                }
            }

            if (changed)
            {
                NotifyChanged();
                Task.Run(delegate
                {
                    RefreshProviderEnvironmentInternal(target);
                    NotifyChanged();
                });
            }
        }

        public SwitcherSnapshot GetSnapshot()
        {
            lock (_stateLock)
            {
                IAgentProvider provider = _registry.GetById(_selectedProviderId) ?? _registry.Primary;
                ProviderEnvironmentStatus env = GetEnvOrEmptyLocked(provider.Id);

                SwitcherSnapshot snap = new SwitcherSnapshot();
                snap.ActiveProviderId = provider.Id;
                snap.ActiveProviderName = provider.DisplayName;
                snap.ActiveProviderShortName = provider.ShortName;
                snap.ActiveProviderTargetName = provider.TargetCredentialName;
                snap.Settings = CloneSettings(_settings);
                snap.Environment = env;
                snap.IsBusy = _isBusy;
                snap.IsAddingAccount = _isAddingAccount;
                snap.BusyMessage = _busyMessage;
                snap.PendingLoginUrl = _pendingLoginUrl;
                snap.ErrorMessage = _errorMessage;
                snap.StatusMessage = _statusMessage;

                foreach (IAgentProvider p in _registry.Implemented)
                {
                    ProviderEnvironmentStatus pEnv = GetEnvOrEmptyLocked(p.Id);
                    List<AccountProfile> pAccounts = GetProviderProfilesSortedLocked(p.Id);

                    string pActiveId;
                    bool pConfirmed;
                    string pUnregEmail;
                    ResolveActiveAccountForProviderLocked(p.Id, pEnv, pAccounts, out pActiveId, out pConfirmed, out pUnregEmail);

                    ProviderSummaryItem summary = new ProviderSummaryItem();
                    summary.Id = p.Id;
                    summary.DisplayName = p.DisplayName;
                    summary.ShortName = p.ShortName;
                    summary.IsImplemented = p.IsImplemented;
                    summary.AccountCount = pAccounts.Count;
                    summary.DesktopInstalled = pEnv.DesktopAppInstalled;
                    summary.ActiveEmail = pEnv.ActiveDesktopCredentialFound ? pEnv.ActiveDesktopEmail : string.Empty;
                    snap.Providers.Add(summary);

                    List<AccountRowView> rows = new List<AccountRowView>();
                    foreach (AccountProfile profile in pAccounts)
                    {
                        UsageSnapshot u;
                        _usageByAccountId.TryGetValue(profile.Id, out u);

                        AccountRowView row = new AccountRowView();
                        row.Profile = CloneProfile(profile);
                        row.IsActive = !string.IsNullOrEmpty(pActiveId) &&
                                       string.Equals(profile.Id, pActiveId, StringComparison.OrdinalIgnoreCase);
                        row.Usage = CloneUsage(u);
                        rows.Add(row);
                        snap.AllAccounts.Add(row);
                    }

                    if (string.Equals(p.Id, provider.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        snap.Accounts = rows;
                        snap.ActiveAccountId = pActiveId;
                        snap.ActiveIdentityConfirmed = pConfirmed;
                        snap.UnregisteredLiveEmail = pUnregEmail;
                    }
                }

                return snap;
            }
        }

        public void DismissError()
        {
            lock (_stateLock) { _errorMessage = string.Empty; }
            NotifyChanged();
        }

        public void DismissStatus()
        {
            lock (_stateLock) { _statusMessage = string.Empty; }
            NotifyChanged();
        }

        public void RefreshEnvironment()
        {
            RefreshProviderEnvironmentInternal(ActiveProvider);
            NotifyChanged();
        }

        public Task RefreshEnvironmentAsync()
        {
            IAgentProvider prov = ActiveProvider;
            return Task.Run(delegate
            {
                RefreshProviderEnvironmentInternal(prov);
                NotifyChanged();
            });
        }

        public void RefreshAllEnvironments()
        {
            RefreshAllEnvironmentsInternal();
            NotifyChanged();
        }

        public Task RefreshAllEnvironmentsAsync()
        {
            return Task.Run(delegate
            {
                RefreshAllEnvironmentsInternal();
                NotifyChanged();
            });
        }

        public void UpdateSettings(Action<AppSettings> mutator)
        {
            if (mutator == null) return;
            lock (_stateLock)
            {
                mutator(_settings);
                SaveSettingsLocked(_settings);
            }
            NotifyChanged();
        }

        public void SetLaunchAtLogin(bool enable)
        {
            StartupManager.SetEnabled(enable);
            lock (_stateLock)
            {
                _settings.LaunchAtLogin = enable;
                SaveSettingsLocked(_settings);
            }
            NotifyChanged();
        }

        public void SetCliIsolated(bool isolate)
        {
            CliIsolationManager.SetCliIsolated(isolate);
            IAgentProvider agy = _registry.GetById(AntigravityUnifiedCredential.ProviderId);
            if (agy != null) RefreshProviderEnvironmentInternal(agy);
            lock (_stateLock)
            {
                _statusMessage = isolate
                    ? "agy CLI is now isolated (AGY_UNIFIED_LOGIN=0). Restart open terminals to apply."
                    : "agy CLI restored to unified mode (shares gemini:antigravity-unified with Desktop App).";
                _errorMessage = string.Empty;
            }
            AppLogger.Info("CliIsolation", "Set AGY_UNIFIED_LOGIN isolation=" + isolate);
            NotifyChanged();
        }

        /// <summary>
        /// Finds the best non-active saved account for the active provider with the highest
        /// remaining quota in the user's preferred window (5h or weekly).
        /// Returns null if fewer than 2 accounts exist or none has higher quota.
        /// </summary>
        public AccountRowView FindBestAvailableAccount(string providerId)
        {
            SwitcherSnapshot snap = GetSnapshot();
            string prefWindow = snap.Settings.StatusBarUsageWindow;

            List<AccountRowView> rows = snap.AllAccounts
                .Where(r => string.Equals(r.Profile.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (rows.Count < 2) return null;

            AccountRowView best = null;
            int bestPct = -1;
            foreach (AccountRowView row in rows)
            {
                if (row.IsActive) continue;
                if (row.Usage == null || (row.Usage.Status != "ok" && row.Usage.Status != "stale")) continue;
                int? pct = row.Usage.GetPreferredPercent(prefWindow);
                if (pct.HasValue && pct.Value > bestPct)
                {
                    bestPct = pct.Value;
                    best = row;
                }
            }
            return best;
        }

        public async Task<AccountProfile> RegisterCurrentAccountAsync(CancellationToken ct)
        {
            await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
            IAgentProvider provider = ActiveProvider;
            try
            {
                SetBusy(true, "Reading active " + provider.DisplayName + " account...");
                byte[] liveBytes = provider.ReadActiveCredentialBytes();
                if (liveBytes == null || liveBytes.Length == 0)
                {
                    throw new InvalidOperationException(string.Format(
                        "No active {0} login was found ({1}). Sign in to {0} first, or click '+ Add Account'.",
                        provider.DisplayName,
                        provider.TargetCredentialName));
                }

                try
                {
                    ParsedCredential parsed = provider.ParseAndValidateCredential(liveBytes);
                    AccountProfile saved = UpsertProfileAndSaveCredential(provider.Id, parsed, true);
                    RefreshProviderEnvironmentInternal(provider);
                    SetStatus("Registered " + saved.Email + " for " + provider.DisplayName + ".");
                    AppLogger.Info("Register", "Registered account for " + provider.Id);
                    return saved;
                }
                finally
                {
                    SecureVault.ZeroBytes(liveBytes);
                }
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
                AppLogger.Error("Register", "Failed for " + provider.Id, ex);
                throw;
            }
            finally
            {
                SetBusy(false, string.Empty);
                _mutationLock.Release();
            }
        }

        public async Task<AccountProfile> ImportTokenFileAsync(string filePath, CancellationToken ct)
        {
            await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
            IAgentProvider provider = ActiveProvider;
            try
            {
                SetBusy(true, "Importing " + provider.ShortName + " credential file...");
                SecureVault.AssertNoReparsePoint(filePath);
                byte[] bytes = File.ReadAllBytes(filePath);
                try
                {
                    ParsedCredential parsed = provider.ParseAndValidateCredential(bytes);
                    AccountProfile saved = UpsertProfileAndSaveCredential(provider.Id, parsed, false);
                    RefreshProviderEnvironmentInternal(provider);
                    SetStatus("Imported " + saved.Email + " into " + provider.ShortName + " vault.");
                    return saved;
                }
                finally
                {
                    SecureVault.ZeroBytes(bytes);
                }
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
                AppLogger.Error("Import", "Token import failed for " + provider.Id, ex);
                throw;
            }
            finally
            {
                SetBusy(false, string.Empty);
                _mutationLock.Release();
            }
        }

        public async Task<AccountProfile> AddAccountViaBrowserAsync()
        {
            await _mutationLock.WaitAsync().ConfigureAwait(false);
            IAgentProvider provider = ActiveProvider;
            CancellationTokenSource cts = new CancellationTokenSource();
            lock (_stateLock)
            {
                _addAccountCts = cts;
                _isAddingAccount = true;
                _pendingLoginUrl = string.Empty;
                _errorMessage = string.Empty;
                _statusMessage = string.Empty;
            }
            SetBusy(true, "Starting " + provider.ShortName + " sign-in...");

            try
            {
                if (provider.RequiresLiveSessionForLogin)
                {
                    byte[] existingLive = provider.ReadActiveCredentialBytes();
                    try
                    {
                        if (existingLive != null && existingLive.Length > 0)
                        {
                            ParsedCredential liveParsed = provider.ParseAndValidateCredential(existingLive);
                            UpsertProfileAndSaveCredential(provider.Id, liveParsed, true);
                        }
                    }
                    catch { }
                    finally { SecureVault.ZeroBytes(existingLive); }
                }

                byte[] tokenBytes = await provider.LoginNewAccountAsync(
                    cts.Token,
                    delegate(string url)
                    {
                        lock (_stateLock) { _pendingLoginUrl = url ?? string.Empty; }
                        NotifyChanged();
                    },
                    delegate(string status)
                    {
                        lock (_stateLock) { _busyMessage = status ?? string.Empty; }
                        NotifyChanged();
                    }).ConfigureAwait(false);

                try
                {
                    ParsedCredential parsed = provider.ParseAndValidateCredential(tokenBytes);
                    AccountProfile saved = UpsertProfileAndSaveCredential(provider.Id, parsed, provider.RequiresLiveSessionForLogin);
                    RefreshProviderEnvironmentInternal(provider);
                    SetStatus(provider.RequiresLiveSessionForLogin
                        ? ("Added and signed into " + saved.Email + " for " + provider.DisplayName + ".")
                        : ("Added " + saved.Email + " safely without disturbing your active " + provider.ShortName + " login."));
                    AppLogger.Info("AddAccount", "Added new account for " + provider.Id);
                    return saved;
                }
                finally { SecureVault.ZeroBytes(tokenBytes); }
            }
            catch (OperationCanceledException)
            {
                RefreshProviderEnvironmentInternal(provider);
                SetStatus("Add account cancelled.");
                return null;
            }
            catch (Exception ex)
            {
                RefreshProviderEnvironmentInternal(provider);
                SetError(ex.Message);
                AppLogger.Error("AddAccount", "Failed for " + provider.Id, ex);
                return null;
            }
            finally
            {
                lock (_stateLock)
                {
                    _isAddingAccount = false;
                    _pendingLoginUrl = string.Empty;
                    _addAccountCts = null;
                }
                cts.Dispose();
                SetBusy(false, string.Empty);
                _mutationLock.Release();
            }
        }

        public void CancelAddAccount()
        {
            CancellationTokenSource cts;
            lock (_stateLock) { cts = _addAccountCts; }
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        public async Task<SwitchOutcome> SwitchAccountAsync(string targetAccountId, CancellationToken ct)
        {
            await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
            Stopwatch sw = Stopwatch.StartNew();
            byte[] targetBytes = null;
            byte[] backupLiveBytes = null;

            try
            {
                AccountProfile targetProfile;
                bool autoRestart;
                lock (_stateLock)
                {
                    targetProfile = _index.Accounts.FirstOrDefault(a =>
                        string.Equals(a.Id, targetAccountId, StringComparison.OrdinalIgnoreCase));
                    autoRestart = _settings.AutoRestartDesktopApp;
                }
                if (targetProfile == null)
                {
                    throw new InvalidOperationException("Selected account was not found.");
                }

                IAgentProvider provider = _registry.GetById(targetProfile.ProviderId) ?? ActiveProvider;

                targetBytes = _vault.LoadCredentialBytes(targetProfile.Id);
                if (targetBytes == null || targetBytes.Length == 0)
                {
                    throw new InvalidOperationException("The selected account has no saved credential file in the vault.");
                }

                ParsedCredential targetParsed = provider.ParseAndValidateCredential(targetBytes);
                if (!string.Equals(targetParsed.GetEffectiveIdentityKey(), targetProfile.GetEffectiveIdentityKey(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Saved vault credential identity does not match the selected profile.");
                }

                // Step 1: Unregistered live account guard
                byte[] preCheckLive = provider.ReadActiveCredentialBytes();
                AccountProfile outgoingProfile = null;
                try
                {
                    if (preCheckLive != null && preCheckLive.Length > 0)
                    {
                        ParsedCredential liveParsed = provider.ParseAndValidateCredential(preCheckLive);
                        string liveKey = liveParsed.GetEffectiveIdentityKey();
                        if (string.Equals(liveKey, targetProfile.GetEffectiveIdentityKey(), StringComparison.OrdinalIgnoreCase))
                        {
                            _vault.SaveCredentialBytes(targetProfile.Id, liveParsed.NormalizedRawBytes);
                            lock (_stateLock)
                            {
                                targetProfile.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                                SetActiveAccountIdForProviderLocked(provider.Id, targetProfile.Id);
                                SaveIndexLocked(_index);
                            }
                            RefreshProviderEnvironmentInternal(provider);
                            string alreadyMsg = targetProfile.Email + " is already active in " + provider.DisplayName + ".";
                            SetStatus(alreadyMsg);
                            return new SwitchOutcome { Succeeded = true, Message = alreadyMsg };
                        }

                        lock (_stateLock)
                        {
                            outgoingProfile = FindProfileByIdentityLocked(provider.Id, liveKey);
                        }
                        if (outgoingProfile == null)
                        {
                            throw new InvalidOperationException(string.Format(
                                "{0} is currently signed into {1}, which is not saved yet. Click 'Register Current Account' first so you don't lose that login.",
                                provider.DisplayName,
                                liveParsed.Email));
                        }
                    }
                }
                finally { SecureVault.ZeroBytes(preCheckLive); }

                // Step 2: Close Desktop App cleanly BEFORE swapping live credential
                bool wasDesktopRunning = false;
                bool manualRestartRequired = false;
                ProviderEnvironmentStatus env = RefreshProviderEnvironmentInternal(provider);

                if (autoRestart)
                {
                    if (env.DesktopAppRunning)
                    {
                        SetBusy(true, "Stopping " + provider.DisplayName + "...");
                        wasDesktopRunning = await provider.CloseDesktopAppAsync(ct, delegate(string s)
                        {
                            lock (_stateLock) { _busyMessage = s; }
                            NotifyChanged();
                        }).ConfigureAwait(false);
                    }
                }
                else if (env.DesktopAppRunning)
                {
                    manualRestartRequired = true;
                }

                // Step 3: Sync back outgoing refreshed live credential AFTER close
                SetBusy(true, "Syncing outgoing session & switching to " + targetProfile.Email + "...");
                backupLiveBytes = provider.ReadActiveCredentialBytes();
                if (backupLiveBytes != null && backupLiveBytes.Length > 0 && outgoingProfile != null)
                {
                    try
                    {
                        ParsedCredential postCloseParsed = provider.ParseAndValidateCredential(backupLiveBytes);
                        if (string.Equals(postCloseParsed.GetEffectiveIdentityKey(), outgoingProfile.GetEffectiveIdentityKey(), StringComparison.OrdinalIgnoreCase))
                        {
                            _vault.SaveCredentialBytes(outgoingProfile.Id, postCloseParsed.NormalizedRawBytes);
                            lock (_stateLock)
                            {
                                outgoingProfile.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                            }
                        }
                    }
                    catch { }
                }

                // Step 4: Write target credential + read-back verification + rollback on error
                try
                {
                    provider.WriteActiveCredentialBytes(targetParsed.NormalizedRawBytes);

                    byte[] verifyBytes = provider.ReadActiveCredentialBytes();
                    try
                    {
                        if (verifyBytes == null || verifyBytes.Length == 0)
                        {
                            throw new InvalidOperationException("Verification failed: active credential is empty after write.");
                        }
                        ParsedCredential verified = provider.ParseAndValidateCredential(verifyBytes);
                        if (!string.Equals(verified.GetEffectiveIdentityKey(), targetProfile.GetEffectiveIdentityKey(), StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("Verification failed: written credential identity does not match target account.");
                        }
                    }
                    finally { SecureVault.ZeroBytes(verifyBytes); }
                }
                catch (Exception writeEx)
                {
                    if (backupLiveBytes != null && backupLiveBytes.Length > 0)
                    {
                        try
                        {
                            provider.WriteActiveCredentialBytes(backupLiveBytes);
                        }
                        catch (Exception rollbackEx)
                        {
                            throw new InvalidOperationException(
                                writeEx.Message + " Restoring the previous credential also failed: " + rollbackEx.Message,
                                writeEx);
                        }
                    }
                    throw;
                }

                // Step 5: Persist new active account metadata
                lock (_stateLock)
                {
                    targetProfile.LastUsedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                    SetActiveAccountIdForProviderLocked(provider.Id, targetProfile.Id);
                    SaveIndexLocked(_index);
                }

                // Step 6: Immediately relaunch Desktop App
                bool relaunched = false;
                if (autoRestart && (wasDesktopRunning || env.DesktopAppInstalled))
                {
                    SetBusy(true, "Launching " + provider.DisplayName + "...");
                    try
                    {
                        provider.LaunchDesktopApp();
                        relaunched = true;
                    }
                    catch (Exception launchEx)
                    {
                        RefreshProviderEnvironmentInternal(provider);
                        string msg = "Switched to " + targetProfile.Email + ", but " + provider.DisplayName + " could not be opened automatically: " + launchEx.Message;
                        SetError(msg);
                        return new SwitchOutcome { Succeeded = true, DesktopRestarted = false, ManualRestartRequired = true, Message = msg };
                    }
                }

                RefreshProviderEnvironmentInternal(provider);
                sw.Stop();
                string elapsed = (sw.Elapsed.TotalSeconds < 0.1) ? "0.1s" : sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "s";
                string okMsg = relaunched
                    ? string.Format("Switched {0} to {1} in {2}.", provider.DisplayName, targetProfile.Email, elapsed)
                    : (manualRestartRequired
                        ? string.Format("Switched credential to {0} ({1}). Reopen {2} to apply.", targetProfile.Email, elapsed, provider.DisplayName)
                        : string.Format("Switched {0} credential to {1} in {2}.", provider.DisplayName, targetProfile.Email, elapsed));

                SetStatus(okMsg);
                AppLogger.Info("Switch", "Switched " + provider.Id + " in " + elapsed + " (relaunched=" + relaunched + ")");
                return new SwitchOutcome { Succeeded = true, DesktopRestarted = relaunched, ManualRestartRequired = manualRestartRequired, Message = okMsg };
            }
            catch (Exception ex)
            {
                SetError(ex.Message);
                AppLogger.Error("Switch", "Switch failed", ex);
                return new SwitchOutcome { Succeeded = false, Message = ex.Message };
            }
            finally
            {
                SecureVault.ZeroBytes(targetBytes);
                SecureVault.ZeroBytes(backupLiveBytes);
                SetBusy(false, string.Empty);
                _mutationLock.Release();
            }
        }

        public void SetAccountNote(string accountId, string note)
        {
            bool changed = false;
            lock (_stateLock)
            {
                AccountProfile p = _index.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                if (p != null)
                {
                    p.Note = (note ?? string.Empty).Trim();
                    SaveIndexLocked(_index);
                    changed = true;
                }
            }
            if (changed) NotifyChanged();
        }

        public void MoveAccount(string sourceId, string targetId)
        {
            if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase)) return;
            bool changed = false;
            lock (_stateLock)
            {
                AccountProfile src = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, sourceId, StringComparison.OrdinalIgnoreCase));
                AccountProfile dst = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (src == null || dst == null) return;
                if (!string.Equals(src.ProviderId, dst.ProviderId, StringComparison.OrdinalIgnoreCase)) return;

                List<AccountProfile> sameProvider = GetProviderProfilesSortedLocked(src.ProviderId);
                int srcIdx = sameProvider.FindIndex(a => string.Equals(a.Id, sourceId, StringComparison.OrdinalIgnoreCase));
                int dstIdx = sameProvider.FindIndex(a => string.Equals(a.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (srcIdx < 0 || dstIdx < 0) return;

                AccountProfile moved = sameProvider[srcIdx];
                sameProvider.RemoveAt(srcIdx);
                sameProvider.Insert(dstIdx, moved);
                for (int i = 0; i < sameProvider.Count; i++) sameProvider[i].SortOrder = i;
                SaveIndexLocked(_index);
                changed = true;
            }
            if (changed) NotifyChanged();
        }

        public void MoveAccountByOffset(string accountId, int delta)
        {
            if (delta == 0) return;
            bool changed = false;
            lock (_stateLock)
            {
                AccountProfile target = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                if (target == null) return;
                List<AccountProfile> same = GetProviderProfilesSortedLocked(target.ProviderId);
                int idx = same.FindIndex(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                int nextIdx = idx + delta;
                if (idx < 0 || nextIdx < 0 || nextIdx >= same.Count) return;

                AccountProfile moved = same[idx];
                same.RemoveAt(idx);
                same.Insert(nextIdx, moved);
                for (int i = 0; i < same.Count; i++) same[i].SortOrder = i;
                SaveIndexLocked(_index);
                changed = true;
            }
            if (changed) NotifyChanged();
        }

        public void RemoveAccount(string accountId)
        {
            string providerId = null;
            string removedEmail = null;
            lock (_stateLock)
            {
                AccountProfile p = _index.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                if (p == null) return;

                providerId = p.ProviderId;
                removedEmail = p.Email;
                _vault.DeleteCredential(p.Id);
                _index.Accounts.Remove(p);

                string currentActive;
                if (_index.ActiveAccountIdsByProvider.TryGetValue(providerId, out currentActive) &&
                    string.Equals(currentActive, p.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _index.ActiveAccountIdsByProvider[providerId] = string.Empty;
                }
                if (string.Equals(_index.ActiveAccountId, p.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _index.ActiveAccountId = string.Empty;
                }

                _usageByAccountId.Remove(p.Id);
                List<AccountProfile> remaining = GetProviderProfilesSortedLocked(providerId);
                for (int i = 0; i < remaining.Count; i++) remaining[i].SortOrder = i;

                SaveIndexLocked(_index);
                SaveUsageCacheLocked();
                _statusMessage = "Removed " + removedEmail + " from vault (your active Desktop login was not logged out).";
            }

            IAgentProvider prov = _registry.GetById(providerId);
            if (prov != null) RefreshProviderEnvironmentInternal(prov);
            NotifyChanged();
        }

        public int ExportEncryptedBackup(string destinationPath, string passphrase)
        {
            VaultBackupService.BackupBundle bundle = new VaultBackupService.BackupBundle();
            List<AccountProfile> allProfiles;
            lock (_stateLock)
            {
                allProfiles = _index.Accounts.Select(CloneProfile).ToList();
            }

            foreach (AccountProfile p in allProfiles)
            {
                byte[] secret = _vault.LoadCredentialBytes(p.Id);
                if (secret == null || secret.Length == 0) continue;
                try
                {
                    bundle.Accounts.Add(new VaultBackupService.BackupAccountEntry
                    {
                        Profile = p,
                        CredentialBase64 = Convert.ToBase64String(secret)
                    });
                }
                finally { SecureVault.ZeroBytes(secret); }
            }

            VaultBackupService.ExportEncryptedBackup(destinationPath, passphrase, bundle);
            SetStatus(string.Format("Exported {0} encrypted account(s) to backup.", bundle.Accounts.Count));
            AppLogger.Info("Backup", "Exported " + bundle.Accounts.Count + " accounts.");
            return bundle.Accounts.Count;
        }

        public int ImportEncryptedBackup(string sourcePath, string passphrase)
        {
            VaultBackupService.BackupBundle bundle = VaultBackupService.ImportEncryptedBackup(sourcePath, passphrase);
            int restored = 0;
            int skipped = 0;

            foreach (VaultBackupService.BackupAccountEntry entry in bundle.Accounts)
            {
                if (entry == null || entry.Profile == null || string.IsNullOrWhiteSpace(entry.CredentialBase64))
                {
                    skipped++;
                    continue;
                }

                IAgentProvider prov = _registry.GetById(entry.Profile.ProviderId);
                if (prov == null || !prov.IsImplemented)
                {
                    skipped++;
                    continue;
                }

                byte[] raw = null;
                try
                {
                    raw = Convert.FromBase64String(entry.CredentialBase64);
                    ParsedCredential parsed = prov.ParseAndValidateCredential(raw);
                    AccountProfile saved = UpsertProfileAndSaveCredential(prov.Id, parsed, false);
                    if (!string.IsNullOrWhiteSpace(entry.Profile.Note))
                    {
                        SetAccountNote(saved.Id, entry.Profile.Note);
                    }
                    restored++;
                }
                catch
                {
                    skipped++;
                }
                finally { SecureVault.ZeroBytes(raw); }
            }

            RefreshAllEnvironmentsInternal();
            string msg = skipped > 0
                ? string.Format("Restored {0} account(s) from backup ({1} skipped due to local machine key or unsupported provider).", restored, skipped)
                : string.Format("Restored {0} account(s) from encrypted backup.", restored);
            SetStatus(msg);
            AppLogger.Info("Backup", msg);
            return restored;
        }

        /// <summary>
        /// Refreshes a single saved account's quota immediately (triggered via right-click context menu).
        /// </summary>
        public async Task RefreshSingleAccountUsageAsync(string accountId, CancellationToken ct)
        {
            AccountProfile profile;
            lock (_stateLock)
            {
                AccountProfile p = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
                profile = p != null ? CloneProfile(p) : null;
            }
            if (profile == null) return;

            IAgentProvider provider = _registry.GetById(profile.ProviderId);
            if (provider == null || !provider.IsImplemented) return;

            ProviderEnvironmentStatus env = RefreshProviderEnvironmentInternal(provider);
            string activeId;
            lock (_stateLock)
            {
                bool c; string u;
                ResolveActiveAccountForProviderLocked(provider.Id, env, GetProviderProfilesSortedLocked(provider.Id), out activeId, out c, out u);
            }

            await RefreshOneAccountCoreAsync(provider, profile, activeId, ct).ConfigureAwait(false);
            lock (_stateLock) { SaveUsageCacheLocked(); }
            NotifyChanged();
        }

        /// <summary>
        /// Per-provider usage refresh with bounded 2-way concurrency so switching tabs NEVER drops refreshes
        /// and multi-account refresh is 2x faster while avoiding rate-limit bursts.
        /// </summary>
        public async Task RefreshUsageAllAsync(bool force, CancellationToken ct)
        {
            IAgentProvider provider = ActiveProvider;
            SemaphoreSlim provLock;
            lock (_stateLock)
            {
                DateTimeOffset lastAt;
                if (!force &&
                    _lastAutoRefreshByProvider.TryGetValue(provider.Id, out lastAt) &&
                    (DateTimeOffset.UtcNow - lastAt) < TimeSpan.FromSeconds(25))
                {
                    return;
                }
                if (!_usageLocksByProvider.TryGetValue(provider.Id, out provLock))
                {
                    provLock = new SemaphoreSlim(1, 1);
                    _usageLocksByProvider[provider.Id] = provLock;
                }
            }

            if (!await provLock.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                lock (_stateLock) { _lastAutoRefreshByProvider[provider.Id] = DateTimeOffset.UtcNow; }
                ProviderEnvironmentStatus env = RefreshProviderEnvironmentInternal(provider);

                List<AccountProfile> accounts;
                string activeId;
                lock (_stateLock)
                {
                    List<AccountProfile> rawList = GetProviderProfilesSortedLocked(provider.Id);
                    bool c; string u;
                    ResolveActiveAccountForProviderLocked(provider.Id, env, rawList, out activeId, out c, out u);
                    accounts = rawList
                        .OrderByDescending(a => string.Equals(a.Id, activeId, StringComparison.OrdinalIgnoreCase))
                        .ThenBy(a => a.SortOrder)
                        .Select(CloneProfile)
                        .ToList();
                }

                if (accounts.Count == 0)
                {
                    NotifyChanged();
                    return;
                }

                // Active account refreshes first for instant feedback, then remaining accounts up to 2 in parallel
                await RefreshOneAccountCoreAsync(provider, accounts[0], activeId, ct).ConfigureAwait(false);

                if (accounts.Count > 1)
                {
                    SemaphoreSlim pool = new SemaphoreSlim(2, 2);
                    List<Task> tasks = new List<Task>();
                    for (int i = 1; i < accounts.Count; i++)
                    {
                        AccountProfile acc = accounts[i];
                        tasks.Add(Task.Run(async delegate
                        {
                            await pool.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                await RefreshOneAccountCoreAsync(provider, acc, activeId, ct).ConfigureAwait(false);
                            }
                            finally { pool.Release(); }
                        }, ct));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                lock (_stateLock) { SaveUsageCacheLocked(); }
                NotifyChanged();
            }
            finally
            {
                provLock.Release();
            }
        }

        private async Task RefreshOneAccountCoreAsync(IAgentProvider provider, AccountProfile profile, string activeId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            lock (_stateLock)
            {
                UsageSnapshot existing;
                if (!_usageByAccountId.TryGetValue(profile.Id, out existing))
                {
                    existing = new UsageSnapshot();
                    _usageByAccountId[profile.Id] = existing;
                }
                if (existing.Groups == null || existing.Groups.Count == 0)
                {
                    existing.Status = "loading";
                }
            }
            NotifyChanged();

            byte[] credBytes = null;
            try
            {
                if (!string.IsNullOrEmpty(activeId) &&
                    string.Equals(profile.Id, activeId, StringComparison.OrdinalIgnoreCase))
                {
                    credBytes = provider.ReadActiveCredentialBytes();
                }
                if (credBytes == null || credBytes.Length == 0)
                {
                    credBytes = _vault.LoadCredentialBytes(profile.Id);
                }
                if (credBytes == null || credBytes.Length == 0)
                {
                    SetUsageError(profile.Id, "Missing vault credential.");
                    NotifyChanged();
                    return;
                }

                UsageSnapshot fetched = await provider.FetchUsageAsync(
                    credBytes,
                    profile.GetEffectiveIdentityKey(),
                    ct,
                    delegate(byte[] refreshedBytes)
                    {
                        try
                        {
                            _vault.SaveCredentialBytes(profile.Id, refreshedBytes);
                            lock (_stateLock)
                            {
                                AccountProfile liveProf = _index.Accounts.FirstOrDefault(a =>
                                    string.Equals(a.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                                if (liveProf != null)
                                {
                                    liveProf.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                                    SaveIndexLocked(_index);
                                }
                            }
                        }
                        catch { }
                    }).ConfigureAwait(false);

                string lowTitle = null;
                string lowMsg = null;

                lock (_stateLock)
                {
                    if (!string.IsNullOrWhiteSpace(fetched.PlanType))
                    {
                        AccountProfile liveProf = _index.Accounts.FirstOrDefault(a =>
                            string.Equals(a.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                        if (liveProf != null && !string.Equals(liveProf.UserTier, fetched.PlanType, StringComparison.Ordinal))
                        {
                            liveProf.UserTier = fetched.PlanType;
                            SaveIndexLocked(_index);
                        }
                    }

                    _usageByAccountId[profile.Id] = fetched;

                    if (string.Equals(profile.Id, activeId, StringComparison.OrdinalIgnoreCase) &&
                        fetched.Status == "ok" &&
                        _settings.LowUsageThresholdPercent > 0)
                    {
                        int? pct = fetched.GetPreferredPercent(_settings.StatusBarUsageWindow);
                        if (pct.HasValue && pct.Value <= _settings.LowUsageThresholdPercent)
                        {
                            string key = provider.Id + ":" + profile.Id + ":" + _settings.StatusBarUsageWindow + ":" + pct.Value;
                            if (!string.Equals(key, _lastLowUsageNotifiedKey, StringComparison.Ordinal))
                            {
                                _lastLowUsageNotifiedKey = key;
                                lowTitle = "Low " + provider.ShortName + " Usage";
                                lowMsg = string.Format("{0} has {1}% quota remaining.", profile.Email, pct.Value);
                            }
                        }
                    }
                }

                if (lowTitle != null)
                {
                    Action<string, string> handler = LowUsageDetected;
                    if (handler != null) handler(lowTitle, lowMsg);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SetUsageError(profile.Id, ex.Message);
            }
            finally
            {
                SecureVault.ZeroBytes(credBytes);
            }

            NotifyChanged();
        }

        private void SetupFileWatchers()
        {
            foreach (IAgentProvider p in _registry.Implemented)
            {
                string watchPath = p.WatchFilePath;
                if (string.IsNullOrWhiteSpace(watchPath)) continue;
                try
                {
                    string dir = Path.GetDirectoryName(watchPath);
                    string file = Path.GetFileName(watchPath);
                    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir)) continue;

                    string providerId = p.Id;
                    FileSystemWatcher fsw = new FileSystemWatcher(dir, file);
                    fsw.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime;
                    FileSystemEventHandler onFs = delegate { ScheduleDebouncedEnvRefresh(providerId); };
                    RenamedEventHandler onRen = delegate { ScheduleDebouncedEnvRefresh(providerId); };
                    fsw.Changed += onFs;
                    fsw.Created += onFs;
                    fsw.Deleted += onFs;
                    fsw.Renamed += onRen;
                    fsw.EnableRaisingEvents = true;
                    _watchers.Add(fsw);
                }
                catch { }
            }
        }

        private void ScheduleDebouncedEnvRefresh(string providerId)
        {
            if (_disposed) return;
            lock (_debounceTimers)
            {
                Timer t;
                if (_debounceTimers.TryGetValue(providerId, out t))
                {
                    t.Change(500, Timeout.Infinite);
                }
                else
                {
                    t = new Timer(delegate
                    {
                        if (_disposed) return;
                        IAgentProvider prov = _registry.GetById(providerId);
                        if (prov != null)
                        {
                            RefreshProviderEnvironmentInternal(prov);
                            NotifyChanged();
                        }
                    }, null, 500, Timeout.Infinite);
                    _debounceTimers[providerId] = t;
                }
            }
        }

        private void RefreshAllEnvironmentsInternal()
        {
            IReadOnlyList<IAgentProvider> list = _registry.Implemented;
            if (list.Count <= 1)
            {
                foreach (IAgentProvider p in list) RefreshProviderEnvironmentInternal(p);
                return;
            }

            Task[] tasks = new Task[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                IAgentProvider prov = list[i];
                tasks[i] = Task.Run(delegate { RefreshProviderEnvironmentInternal(prov); });
            }
            Task.WaitAll(tasks);
        }

        private ProviderEnvironmentStatus RefreshProviderEnvironmentInternal(IAgentProvider provider)
        {
            ProviderEnvironmentStatus env = provider.DetectEnvironment();
            lock (_stateLock)
            {
                _envByProviderId[provider.Id] = env;
                ReconcileActiveAccountFromEnvLocked(provider.Id, env);
            }
            return env;
        }

        private ProviderEnvironmentStatus GetEnvOrEmptyLocked(string providerId)
        {
            ProviderEnvironmentStatus env;
            if (_envByProviderId.TryGetValue(providerId, out env) && env != null)
            {
                return env;
            }
            return new ProviderEnvironmentStatus { ProviderId = providerId };
        }

        private List<AccountProfile> GetProviderProfilesSortedLocked(string providerId)
        {
            return _index.Accounts
                .Where(a => string.Equals(a.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.SortOrder)
                .ThenBy(a => a.AddedAtUtc, StringComparer.Ordinal)
                .ToList();
        }

        private AccountProfile FindProfileByIdentityLocked(string providerId, string identityKey)
        {
            if (string.IsNullOrWhiteSpace(identityKey)) return null;
            return _index.Accounts.FirstOrDefault(a =>
                string.Equals(a.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.GetEffectiveIdentityKey(), identityKey, StringComparison.OrdinalIgnoreCase));
        }

        private void ResolveActiveAccountForProviderLocked(
            string providerId,
            ProviderEnvironmentStatus env,
            List<AccountProfile> sortedProfiles,
            out string activeId,
            out bool confirmed,
            out string unregisteredEmail)
        {
            string liveKey = (env != null && env.ActiveDesktopCredentialFound)
                ? (!string.IsNullOrWhiteSpace(env.ActiveDesktopIdentityKey) ? env.ActiveDesktopIdentityKey : env.ActiveDesktopCanonicalEmail)
                : string.Empty;

            if (!string.IsNullOrEmpty(liveKey))
            {
                AccountProfile match = sortedProfiles.FirstOrDefault(a =>
                    string.Equals(a.GetEffectiveIdentityKey(), liveKey, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    activeId = match.Id;
                    confirmed = true;
                    unregisteredEmail = string.Empty;
                    return;
                }

                activeId = string.Empty;
                confirmed = false;
                unregisteredEmail = env.ActiveDesktopEmail;
                return;
            }

            string stored;
            _index.ActiveAccountIdsByProvider.TryGetValue(providerId, out stored);
            if (string.IsNullOrEmpty(stored) && string.Equals(providerId, AntigravityUnifiedCredential.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                stored = _index.ActiveAccountId;
            }
            activeId = stored ?? string.Empty;
            confirmed = false;
            unregisteredEmail = string.Empty;
        }

        private void SetActiveAccountIdForProviderLocked(string providerId, string accountId)
        {
            _index.ActiveAccountIdsByProvider[providerId] = accountId ?? string.Empty;
            if (string.Equals(providerId, AntigravityUnifiedCredential.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                _index.ActiveAccountId = accountId ?? string.Empty;
            }
        }

        private void ReconcileActiveAccountFromEnvLocked(string providerId, ProviderEnvironmentStatus env)
        {
            if (env == null || !env.ActiveDesktopCredentialFound) return;
            string liveKey = !string.IsNullOrWhiteSpace(env.ActiveDesktopIdentityKey)
                ? env.ActiveDesktopIdentityKey
                : env.ActiveDesktopCanonicalEmail;
            AccountProfile match = FindProfileByIdentityLocked(providerId, liveKey);
            if (match == null) return;

            string current;
            _index.ActiveAccountIdsByProvider.TryGetValue(providerId, out current);
            if (!string.Equals(current, match.Id, StringComparison.OrdinalIgnoreCase))
            {
                SetActiveAccountIdForProviderLocked(providerId, match.Id);
                SaveIndexLocked(_index);
            }
        }

        private void SetUsageError(string accountId, string message)
        {
            lock (_stateLock)
            {
                UsageSnapshot existing;
                if (_usageByAccountId.TryGetValue(accountId, out existing) && existing.Groups != null && existing.Groups.Count > 0)
                {
                    existing.Status = "stale";
                    existing.ErrorMessage = message;
                }
                else
                {
                    _usageByAccountId[accountId] = new UsageSnapshot { Status = "error", ErrorMessage = message };
                }
            }
        }

        private AccountProfile UpsertProfileAndSaveCredential(string providerId, ParsedCredential parsed, bool markActive)
        {
            string identityKey = parsed.GetEffectiveIdentityKey();
            AccountProfile existing;
            lock (_stateLock)
            {
                existing = FindProfileByIdentityLocked(providerId, identityKey);
                string now = DateTimeOffset.UtcNow.ToString("O");
                if (existing == null)
                {
                    List<AccountProfile> same = GetProviderProfilesSortedLocked(providerId);
                    existing = new AccountProfile
                    {
                        Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                        ProviderId = providerId,
                        IdentityKey = identityKey,
                        ExternalAccountId = parsed.ExternalAccountId ?? string.Empty,
                        Email = parsed.Email,
                        CanonicalEmail = parsed.CanonicalEmail,
                        DisplayName = parsed.DisplayName ?? string.Empty,
                        AuthMethod = parsed.AuthMethod ?? string.Empty,
                        UserTier = parsed.UserTier ?? string.Empty,
                        SortOrder = same.Count,
                        AddedAtUtc = now,
                        LastSyncedAtUtc = now
                    };
                    _index.Accounts.Add(existing);
                }
                else
                {
                    existing.IdentityKey = identityKey;
                    existing.ExternalAccountId = parsed.ExternalAccountId ?? existing.ExternalAccountId;
                    existing.Email = parsed.Email;
                    existing.CanonicalEmail = parsed.CanonicalEmail;
                    if (!string.IsNullOrWhiteSpace(parsed.DisplayName)) existing.DisplayName = parsed.DisplayName;
                    existing.AuthMethod = parsed.AuthMethod ?? existing.AuthMethod;
                    if (!string.IsNullOrWhiteSpace(parsed.UserTier)) existing.UserTier = parsed.UserTier;
                    existing.LastSyncedAtUtc = now;
                }

                _vault.SaveCredentialBytes(existing.Id, parsed.NormalizedRawBytes);

                if (markActive)
                {
                    existing.LastUsedAtUtc = now;
                    SetActiveAccountIdForProviderLocked(providerId, existing.Id);
                }

                SaveIndexLocked(_index);
                return CloneProfile(existing);
            }
        }

        private void SetBusy(bool busy, string message)
        {
            lock (_stateLock)
            {
                _isBusy = busy;
                _busyMessage = message ?? string.Empty;
            }
            NotifyChanged();
        }

        private void SetStatus(string msg)
        {
            lock (_stateLock)
            {
                _statusMessage = msg ?? string.Empty;
                _errorMessage = string.Empty;
            }
        }

        private void SetError(string msg)
        {
            lock (_stateLock)
            {
                _errorMessage = msg ?? string.Empty;
            }
        }

        private void NotifyChanged()
        {
            Action h = StateChanged;
            if (h != null) h();
        }

        private void LoadUsageCacheIntoMemory()
        {
            try
            {
                if (!File.Exists(_vault.UsageCachePath)) return;
                SecureVault.AssertNoReparsePoint(_vault.UsageCachePath);
                string json = File.ReadAllText(_vault.UsageCachePath);
                UsageCacheDocument doc = JsonCodec.Deserialize<UsageCacheDocument>(json);
                if (doc == null || doc.Entries == null) return;

                foreach (KeyValuePair<string, CachedUsageEntry> kv in doc.Entries)
                {
                    if (kv.Value == null) continue;
                    DateTimeOffset fetched;
                    DateTimeOffset? parsedFetched = null;
                    if (!string.IsNullOrWhiteSpace(kv.Value.FetchedAtUtcIso) &&
                        DateTimeOffset.TryParse(kv.Value.FetchedAtUtcIso, out fetched))
                    {
                        parsedFetched = fetched;
                    }

                    bool isOld = !parsedFetched.HasValue || (DateTimeOffset.UtcNow - parsedFetched.Value) > TimeSpan.FromMinutes(15);
                    string st = kv.Value.Status;
                    if (st == "ok" && isOld) st = "stale";

                    _usageByAccountId[kv.Key] = new UsageSnapshot
                    {
                        Status = st ?? "idle",
                        InfoLine = kv.Value.InfoLine ?? string.Empty,
                        PlanType = kv.Value.PlanType ?? string.Empty,
                        FetchedAtUtc = parsedFetched,
                        Groups = kv.Value.Groups ?? new List<QuotaGroup>()
                    };
                }
            }
            catch { }
        }

        private void SaveUsageCacheLocked()
        {
            try
            {
                UsageCacheDocument doc = new UsageCacheDocument();
                foreach (KeyValuePair<string, UsageSnapshot> kv in _usageByAccountId)
                {
                    UsageSnapshot u = kv.Value;
                    if (u == null) continue;
                    if (u.Status != "ok" && u.Status != "stale" && u.Status != "info") continue;

                    doc.Entries[kv.Key] = new CachedUsageEntry
                    {
                        Status = u.Status,
                        InfoLine = u.InfoLine ?? string.Empty,
                        PlanType = u.PlanType ?? string.Empty,
                        FetchedAtUtcIso = u.FetchedAtUtc.HasValue ? u.FetchedAtUtc.Value.ToString("O") : string.Empty,
                        Groups = u.Groups ?? new List<QuotaGroup>()
                    };
                }
                string json = JsonCodec.SerializeModelPretty(doc);
                SecureVault.WriteAtomicText(_vault.UsageCachePath, json);
            }
            catch { }
        }

        private VaultIndexDocument LoadIndex()
        {
            try
            {
                if (File.Exists(_vault.IndexPath))
                {
                    SecureVault.AssertNoReparsePoint(_vault.IndexPath);
                    string json = File.ReadAllText(_vault.IndexPath);
                    VaultIndexDocument doc = JsonCodec.Deserialize<VaultIndexDocument>(json);
                    if (doc != null)
                    {
                        if (doc.Accounts == null) doc.Accounts = new List<AccountProfile>();
                        if (doc.ActiveAccountIdsByProvider == null)
                            doc.ActiveAccountIdsByProvider = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (AccountProfile a in doc.Accounts)
                        {
                            if (string.IsNullOrWhiteSpace(a.ProviderId)) a.ProviderId = AntigravityUnifiedCredential.ProviderId;
                            if (string.IsNullOrWhiteSpace(a.IdentityKey)) a.IdentityKey = a.GetEffectiveIdentityKey();
                        }
                        if (!string.IsNullOrEmpty(doc.ActiveAccountId) &&
                            !doc.ActiveAccountIdsByProvider.ContainsKey(AntigravityUnifiedCredential.ProviderId))
                        {
                            doc.ActiveAccountIdsByProvider[AntigravityUnifiedCredential.ProviderId] = doc.ActiveAccountId;
                        }
                        return doc;
                    }
                }
            }
            catch { }
            return new VaultIndexDocument();
        }

        private void SaveIndexLocked(VaultIndexDocument doc)
        {
            string json = JsonCodec.SerializeModelPretty(doc);
            SecureVault.WriteAtomicText(_vault.IndexPath, json);
        }

        private AppSettings LoadSettings()
        {
            try
            {
                if (File.Exists(_vault.SettingsPath))
                {
                    SecureVault.AssertNoReparsePoint(_vault.SettingsPath);
                    string json = File.ReadAllText(_vault.SettingsPath);
                    AppSettings s = JsonCodec.Deserialize<AppSettings>(json);
                    if (s != null) return s;
                }
            }
            catch { }
            return new AppSettings();
        }

        private void SaveSettingsLocked(AppSettings settings)
        {
            string json = JsonCodec.SerializeModelPretty(settings);
            SecureVault.WriteAtomicText(_vault.SettingsPath, json);
        }

        private static AccountProfile CloneProfile(AccountProfile p)
        {
            return new AccountProfile
            {
                Id = p.Id,
                ProviderId = p.ProviderId,
                IdentityKey = p.IdentityKey,
                ExternalAccountId = p.ExternalAccountId,
                Email = p.Email,
                CanonicalEmail = p.CanonicalEmail,
                DisplayName = p.DisplayName,
                Note = p.Note,
                AuthMethod = p.AuthMethod,
                UserTier = p.UserTier,
                SortOrder = p.SortOrder,
                AddedAtUtc = p.AddedAtUtc,
                LastUsedAtUtc = p.LastUsedAtUtc,
                LastSyncedAtUtc = p.LastSyncedAtUtc
            };
        }

        private static UsageSnapshot CloneUsage(UsageSnapshot u)
        {
            if (u == null) return new UsageSnapshot();
            UsageSnapshot copy = new UsageSnapshot
            {
                Status = u.Status,
                ErrorMessage = u.ErrorMessage,
                InfoLine = u.InfoLine,
                PlanType = u.PlanType,
                FetchedAtUtc = u.FetchedAtUtc
            };
            if (u.Groups != null)
            {
                foreach (QuotaGroup g in u.Groups)
                {
                    copy.Groups.Add(new QuotaGroup
                    {
                        Name = g.Name,
                        ShortName = g.ShortName,
                        Description = g.Description,
                        FiveHour = CloneBucket(g.FiveHour),
                        Weekly = CloneBucket(g.Weekly)
                    });
                }
            }
            return copy;
        }

        private static QuotaBucket CloneBucket(QuotaBucket b)
        {
            if (b == null) return null;
            return new QuotaBucket
            {
                Id = b.Id,
                Name = b.Name,
                Window = b.Window,
                RemainingFraction = b.RemainingFraction,
                Disabled = b.Disabled,
                ResetTimeUtc = b.ResetTimeUtc,
                Description = b.Description
            };
        }

        private static AppSettings CloneSettings(AppSettings s)
        {
            return new AppSettings
            {
                Theme = s.Theme,
                LastSelectedProviderId = s.LastSelectedProviderId,
                LaunchAtLogin = s.LaunchAtLogin,
                ShowTrayPercentage = s.ShowTrayPercentage,
                StatusBarUsageWindow = s.StatusBarUsageWindow,
                ShowFiveHourUsage = s.ShowFiveHourUsage,
                AutoRestartDesktopApp = s.AutoRestartDesktopApp,
                ConfirmBeforeSwitch = s.ConfirmBeforeSwitch,
                LowUsageThresholdPercent = s.LowUsageThresholdPercent
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (FileSystemWatcher fsw in _watchers)
            {
                try { fsw.EnableRaisingEvents = false; fsw.Dispose(); } catch { }
            }
            _watchers.Clear();
            lock (_debounceTimers)
            {
                foreach (Timer t in _debounceTimers.Values)
                {
                    try { t.Dispose(); } catch { }
                }
                _debounceTimers.Clear();
            }
        }
    }
}
