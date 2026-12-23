using System;
using System.Collections.Generic;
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
    /// Multi-agent controller coordinating Antigravity Desktop, Codex Desktop, and Qoder Desktop
    /// independently with DPAPI-encrypted storage, unregistered-login guards, atomic read-back verification,
    /// automatic rollback, and sequential quota polling.
    /// </summary>
    public sealed class SwitcherController
    {
        private readonly SecureVault _vault;
        private readonly ProviderRegistry _registry;
        private readonly SemaphoreSlim _mutationLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _usageLock = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, UsageSnapshot> _usageByAccountId = new Dictionary<string, UsageSnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ProviderEnvironmentStatus> _envByProviderId = new Dictionary<string, ProviderEnvironmentStatus>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTimeOffset> _lastAutoRefreshByProvider = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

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

        public event Action StateChanged;
        public event Action<string, string> LowUsageDetected;

        public SwitcherController(SecureVault vault, ProviderRegistry registry)
        {
            _vault = vault ?? new SecureVault(null);
            _registry = registry ?? ProviderRegistry.CreateDefault();
            _index = LoadIndex();
            _settings = LoadSettings();

            IAgentProvider initial = _registry.GetById(_settings.LastSelectedProviderId);
            if (initial == null || !initial.IsImplemented)
            {
                initial = _registry.Primary;
            }
            _selectedProviderId = initial.Id;

            RefreshAllEnvironmentsInternal();
        }

        public SecureVault Vault { get { return _vault; } }
        public ProviderRegistry Registry { get { return _registry; } }
        public AppSettings Settings { get { return _settings; } }

        public IAgentProvider ActiveProvider
        {
            get { return _registry.GetById(_selectedProviderId) ?? _registry.Primary; }
        }

        public void SelectProvider(string providerId)
        {
            IAgentProvider target = _registry.GetById(providerId);
            if (target == null || !target.IsImplemented) return;
            if (string.Equals(_selectedProviderId, target.Id, StringComparison.OrdinalIgnoreCase)) return;

            _selectedProviderId = target.Id;
            _settings.LastSelectedProviderId = target.Id;
            SaveSettings(_settings);
            _errorMessage = string.Empty;
            _statusMessage = string.Empty;
            RefreshProviderEnvironmentInternal(target);
            NotifyChanged();
        }

        public SwitcherSnapshot GetSnapshot()
        {
            IAgentProvider provider = ActiveProvider;
            ProviderEnvironmentStatus env = GetEnvOrEmpty(provider.Id);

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

            // Build provider summaries + AllAccounts (for system tray quick-switch menu)
            foreach (IAgentProvider p in _registry.Implemented)
            {
                ProviderEnvironmentStatus pEnv = GetEnvOrEmpty(p.Id);
                List<AccountProfile> pAccounts = GetProviderProfilesSorted(p.Id);

                string pActiveId;
                bool pConfirmed;
                string pUnregEmail;
                ResolveActiveAccountForProvider(p.Id, pEnv, pAccounts, out pActiveId, out pConfirmed, out pUnregEmail);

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
                    lock (_usageByAccountId)
                    {
                        _usageByAccountId.TryGetValue(profile.Id, out u);
                    }
                    AccountRowView row = new AccountRowView();
                    row.Profile = CloneProfile(profile);
                    row.IsActive = !string.IsNullOrEmpty(pActiveId) &&
                                   string.Equals(profile.Id, pActiveId, StringComparison.OrdinalIgnoreCase);
                    row.Usage = u ?? new UsageSnapshot();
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

        public void DismissError()
        {
            _errorMessage = string.Empty;
            NotifyChanged();
        }

        public void DismissStatus()
        {
            _statusMessage = string.Empty;
            NotifyChanged();
        }

        public void RefreshEnvironment()
        {
            RefreshProviderEnvironmentInternal(ActiveProvider);
            NotifyChanged();
        }

        public void RefreshAllEnvironments()
        {
            RefreshAllEnvironmentsInternal();
            NotifyChanged();
        }

        public void UpdateSettings(Action<AppSettings> mutator)
        {
            if (mutator == null) return;
            mutator(_settings);
            SaveSettings(_settings);
            NotifyChanged();
        }

        public void SetLaunchAtLogin(bool enable)
        {
            StartupManager.SetEnabled(enable);
            _settings.LaunchAtLogin = enable;
            SaveSettings(_settings);
            NotifyChanged();
        }

        public void SetCliIsolated(bool isolate)
        {
            CliIsolationManager.SetCliIsolated(isolate);
            IAgentProvider agy = _registry.GetById(AntigravityUnifiedCredential.ProviderId);
            if (agy != null) RefreshProviderEnvironmentInternal(agy);
            _statusMessage = isolate
                ? "agy CLI is now isolated (AGY_UNIFIED_LOGIN=0). Restart open terminals to apply."
                : "agy CLI restored to unified mode (shares gemini:antigravity-unified with Desktop App).";
            _errorMessage = string.Empty;
            NotifyChanged();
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
                    _statusMessage = "Registered " + saved.Email + " for " + provider.DisplayName + ".";
                    _errorMessage = string.Empty;
                    return saved;
                }
                finally
                {
                    SecureVault.ZeroBytes(liveBytes);
                }
            }
            catch (Exception ex)
            {
                _errorMessage = ex.Message;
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
                    _statusMessage = "Imported " + saved.Email + " into " + provider.ShortName + " vault.";
                    _errorMessage = string.Empty;
                    return saved;
                }
                finally
                {
                    SecureVault.ZeroBytes(bytes);
                }
            }
            catch (Exception ex)
            {
                _errorMessage = ex.Message;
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
            _addAccountCts = cts;
            _isAddingAccount = true;
            _pendingLoginUrl = string.Empty;
            _errorMessage = string.Empty;
            _statusMessage = string.Empty;
            SetBusy(true, "Starting " + provider.ShortName + " sign-in...");

            try
            {
                // For providers that use their native Desktop sign-in screen (e.g. Qoder),
                // auto-save any unregistered live login into the vault first so it can NEVER be lost!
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
                    finally
                    {
                        SecureVault.ZeroBytes(existingLive);
                    }
                }

                byte[] tokenBytes = await provider.LoginNewAccountAsync(
                    cts.Token,
                    delegate(string url)
                    {
                        _pendingLoginUrl = url ?? string.Empty;
                        NotifyChanged();
                    },
                    delegate(string status)
                    {
                        _busyMessage = status ?? string.Empty;
                        NotifyChanged();
                    }).ConfigureAwait(false);

                try
                {
                    ParsedCredential parsed = provider.ParseAndValidateCredential(tokenBytes);
                    AccountProfile saved = UpsertProfileAndSaveCredential(provider.Id, parsed, provider.RequiresLiveSessionForLogin);
                    RefreshProviderEnvironmentInternal(provider);
                    _statusMessage = provider.RequiresLiveSessionForLogin
                        ? ("Added and signed into " + saved.Email + " for " + provider.DisplayName + ".")
                        : ("Added " + saved.Email + " safely without disturbing your active " + provider.ShortName + " login.");
                    _errorMessage = string.Empty;
                    return saved;
                }
                finally
                {
                    SecureVault.ZeroBytes(tokenBytes);
                }
            }
            catch (OperationCanceledException)
            {
                RefreshProviderEnvironmentInternal(provider);
                _statusMessage = "Add account cancelled.";
                return null;
            }
            catch (Exception ex)
            {
                RefreshProviderEnvironmentInternal(provider);
                _errorMessage = ex.Message;
                return null;
            }
            finally
            {
                _isAddingAccount = false;
                _pendingLoginUrl = string.Empty;
                _addAccountCts = null;
                cts.Dispose();
                SetBusy(false, string.Empty);
                _mutationLock.Release();
            }
        }

        public void CancelAddAccount()
        {
            CancellationTokenSource cts = _addAccountCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        /// <summary>
        /// 1-click atomic account switch for whichever provider owns targetAccountId
        /// (works from main UI AND directly from system tray for any of Antigravity / Codex / Qoder!).
        /// </summary>
        public async Task<SwitchOutcome> SwitchAccountAsync(string targetAccountId, CancellationToken ct)
        {
            await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
            byte[] targetBytes = null;
            byte[] backupLiveBytes = null;

            try
            {
                AccountProfile targetProfile = _index.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Id, targetAccountId, StringComparison.OrdinalIgnoreCase));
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

                // Step 1: Inspect live credential BEFORE closing Desktop App (unregistered guard).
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
                            targetProfile.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                            SetActiveAccountIdForProvider(provider.Id, targetProfile.Id);
                            SaveIndex(_index);
                            RefreshProviderEnvironmentInternal(provider);
                            _statusMessage = targetProfile.Email + " is already active in " + provider.DisplayName + ".";
                            _errorMessage = string.Empty;
                            return new SwitchOutcome
                            {
                                Succeeded = true,
                                DesktopRestarted = false,
                                ManualRestartRequired = false,
                                Message = _statusMessage
                            };
                        }

                        outgoingProfile = FindProfileByIdentity(provider.Id, liveKey);
                        if (outgoingProfile == null)
                        {
                            throw new InvalidOperationException(string.Format(
                                "{0} is currently signed into {1}, which is not saved yet. Click 'Register Current Account' first so you don't lose that login.",
                                provider.DisplayName,
                                liveParsed.Email));
                        }
                    }
                }
                finally
                {
                    SecureVault.ZeroBytes(preCheckLive);
                }

                // Step 2: Close Desktop App cleanly BEFORE swapping live credential.
                bool wasDesktopRunning = false;
                bool manualRestartRequired = false;
                ProviderEnvironmentStatus env = RefreshProviderEnvironmentInternal(provider);

                if (_settings.AutoRestartDesktopApp)
                {
                    if (env.DesktopAppRunning)
                    {
                        SetBusy(true, "Stopping " + provider.DisplayName + "...");
                        wasDesktopRunning = await provider.CloseDesktopAppAsync(ct, delegate(string s)
                        {
                            _busyMessage = s;
                            NotifyChanged();
                        }).ConfigureAwait(false);
                    }
                }
                else if (env.DesktopAppRunning)
                {
                    manualRestartRequired = true;
                }

                // Step 3: Read & sync back outgoing live credential AFTER Desktop App has exited.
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
                            outgoingProfile.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                        }
                    }
                    catch { }
                }

                // Step 4: Write target credential + read-back verification + rollback on failure.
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
                    finally
                    {
                        SecureVault.ZeroBytes(verifyBytes);
                    }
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

                // Step 5: Save updated active account metadata.
                targetProfile.LastUsedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                SetActiveAccountIdForProvider(provider.Id, targetProfile.Id);
                SaveIndex(_index);

                // Step 6: Immediately relaunch Desktop App.
                bool relaunched = false;
                if (_settings.AutoRestartDesktopApp && (wasDesktopRunning || env.DesktopAppInstalled))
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
                        _errorMessage = "Switched to " + targetProfile.Email + ", but " + provider.DisplayName + " could not be opened automatically: " + launchEx.Message;
                        return new SwitchOutcome
                        {
                            Succeeded = true,
                            DesktopRestarted = false,
                            ManualRestartRequired = true,
                            Message = _errorMessage
                        };
                    }
                }

                RefreshProviderEnvironmentInternal(provider);
                _errorMessage = string.Empty;
                _statusMessage = relaunched
                    ? ("Switched " + provider.DisplayName + " to " + targetProfile.Email + ".")
                    : (manualRestartRequired
                        ? ("Switched credential to " + targetProfile.Email + ". Reopen " + provider.DisplayName + " to apply.")
                        : ("Switched " + provider.DisplayName + " credential to " + targetProfile.Email + "."));

                return new SwitchOutcome
                {
                    Succeeded = true,
                    DesktopRestarted = relaunched,
                    ManualRestartRequired = manualRestartRequired,
                    Message = _statusMessage
                };
            }
            catch (Exception ex)
            {
                _errorMessage = ex.Message;
                return new SwitchOutcome
                {
                    Succeeded = false,
                    Message = ex.Message
                };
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
            AccountProfile p = _index.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (p == null) return;
            p.Note = (note ?? string.Empty).Trim();
            SaveIndex(_index);
            NotifyChanged();
        }

        public void MoveAccount(string sourceId, string targetId)
        {
            if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase)) return;
            AccountProfile src = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            AccountProfile dst = _index.Accounts.FirstOrDefault(a => string.Equals(a.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (src == null || dst == null) return;
            if (!string.Equals(src.ProviderId, dst.ProviderId, StringComparison.OrdinalIgnoreCase)) return;

            List<AccountProfile> sameProvider = GetProviderProfilesSorted(src.ProviderId);
            int srcIdx = sameProvider.FindIndex(a => string.Equals(a.Id, sourceId, StringComparison.OrdinalIgnoreCase));
            int dstIdx = sameProvider.FindIndex(a => string.Equals(a.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (srcIdx < 0 || dstIdx < 0) return;

            AccountProfile moved = sameProvider[srcIdx];
            sameProvider.RemoveAt(srcIdx);
            sameProvider.Insert(dstIdx, moved);
            for (int i = 0; i < sameProvider.Count; i++)
            {
                sameProvider[i].SortOrder = i;
            }
            SaveIndex(_index);
            NotifyChanged();
        }

        public void RemoveAccount(string accountId)
        {
            AccountProfile p = _index.Accounts.FirstOrDefault(a =>
                string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (p == null) return;

            string providerId = p.ProviderId;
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

            lock (_usageByAccountId)
            {
                _usageByAccountId.Remove(p.Id);
            }

            List<AccountProfile> remaining = GetProviderProfilesSorted(providerId);
            for (int i = 0; i < remaining.Count; i++)
            {
                remaining[i].SortOrder = i;
            }

            SaveIndex(_index);
            IAgentProvider prov = _registry.GetById(providerId);
            if (prov != null) RefreshProviderEnvironmentInternal(prov);
            _statusMessage = "Removed " + p.Email + " from vault (your active Desktop login was not logged out).";
            NotifyChanged();
        }

        public async Task RefreshUsageAllAsync(bool force, CancellationToken ct)
        {
            IAgentProvider provider = ActiveProvider;
            DateTimeOffset lastAt;
            if (!force &&
                _lastAutoRefreshByProvider.TryGetValue(provider.Id, out lastAt) &&
                (DateTimeOffset.UtcNow - lastAt) < TimeSpan.FromSeconds(25))
            {
                return;
            }

            if (!await _usageLock.WaitAsync(0, ct).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                _lastAutoRefreshByProvider[provider.Id] = DateTimeOffset.UtcNow;
                ProviderEnvironmentStatus env = RefreshProviderEnvironmentInternal(provider);

                List<AccountProfile> accounts = GetProviderProfilesSorted(provider.Id);
                if (accounts.Count == 0)
                {
                    NotifyChanged();
                    return;
                }

                string activeId;
                bool confirmed;
                string unreg;
                ResolveActiveAccountForProvider(provider.Id, env, accounts, out activeId, out confirmed, out unreg);

                accounts = accounts
                    .OrderByDescending(a => string.Equals(a.Id, activeId, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(a => a.SortOrder)
                    .ToList();

                foreach (AccountProfile profile in accounts)
                {
                    ct.ThrowIfCancellationRequested();

                    lock (_usageByAccountId)
                    {
                        UsageSnapshot existing;
                        if (!_usageByAccountId.TryGetValue(profile.Id, out existing))
                        {
                            existing = new UsageSnapshot();
                            _usageByAccountId[profile.Id] = existing;
                        }
                        existing.Status = "loading";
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
                            continue;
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
                                    profile.LastSyncedAtUtc = DateTimeOffset.UtcNow.ToString("O");
                                    SaveIndex(_index);
                                }
                                catch { }
                            }).ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(fetched.PlanType) &&
                            !string.Equals(profile.UserTier, fetched.PlanType, StringComparison.Ordinal))
                        {
                            profile.UserTier = fetched.PlanType;
                            SaveIndex(_index);
                        }

                        lock (_usageByAccountId)
                        {
                            _usageByAccountId[profile.Id] = fetched;
                        }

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
                                    Action<string, string> handler = LowUsageDetected;
                                    if (handler != null)
                                    {
                                        handler("Low " + provider.ShortName + " Usage",
                                            string.Format("{0} has {1}% quota remaining.", profile.Email, pct.Value));
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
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
            }
            finally
            {
                _usageLock.Release();
            }
        }

        private void RefreshAllEnvironmentsInternal()
        {
            foreach (IAgentProvider p in _registry.Implemented)
            {
                RefreshProviderEnvironmentInternal(p);
            }
        }

        private ProviderEnvironmentStatus RefreshProviderEnvironmentInternal(IAgentProvider provider)
        {
            ProviderEnvironmentStatus env = provider.DetectEnvironment();
            lock (_envByProviderId)
            {
                _envByProviderId[provider.Id] = env;
            }
            ReconcileActiveAccountFromEnv(provider.Id, env);
            return env;
        }

        private ProviderEnvironmentStatus GetEnvOrEmpty(string providerId)
        {
            lock (_envByProviderId)
            {
                ProviderEnvironmentStatus env;
                if (_envByProviderId.TryGetValue(providerId, out env) && env != null)
                {
                    return env;
                }
            }
            return new ProviderEnvironmentStatus { ProviderId = providerId };
        }

        private List<AccountProfile> GetProviderProfilesSorted(string providerId)
        {
            return _index.Accounts
                .Where(a => string.Equals(a.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.SortOrder)
                .ThenBy(a => a.AddedAtUtc, StringComparer.Ordinal)
                .ToList();
        }

        private AccountProfile FindProfileByIdentity(string providerId, string identityKey)
        {
            if (string.IsNullOrWhiteSpace(identityKey)) return null;
            return _index.Accounts.FirstOrDefault(a =>
                string.Equals(a.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.GetEffectiveIdentityKey(), identityKey, StringComparison.OrdinalIgnoreCase));
        }

        private void ResolveActiveAccountForProvider(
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

        private void SetActiveAccountIdForProvider(string providerId, string accountId)
        {
            _index.ActiveAccountIdsByProvider[providerId] = accountId ?? string.Empty;
            if (string.Equals(providerId, AntigravityUnifiedCredential.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                _index.ActiveAccountId = accountId ?? string.Empty;
            }
        }

        private void ReconcileActiveAccountFromEnv(string providerId, ProviderEnvironmentStatus env)
        {
            if (env == null || !env.ActiveDesktopCredentialFound) return;
            string liveKey = !string.IsNullOrWhiteSpace(env.ActiveDesktopIdentityKey)
                ? env.ActiveDesktopIdentityKey
                : env.ActiveDesktopCanonicalEmail;
            AccountProfile match = FindProfileByIdentity(providerId, liveKey);
            if (match == null) return;

            string current;
            _index.ActiveAccountIdsByProvider.TryGetValue(providerId, out current);
            if (!string.Equals(current, match.Id, StringComparison.OrdinalIgnoreCase))
            {
                SetActiveAccountIdForProvider(providerId, match.Id);
                SaveIndex(_index);
            }
        }

        private void SetUsageError(string accountId, string message)
        {
            lock (_usageByAccountId)
            {
                UsageSnapshot existing;
                if (_usageByAccountId.TryGetValue(accountId, out existing) && existing.Groups.Count > 0)
                {
                    existing.Status = "stale";
                    existing.ErrorMessage = message;
                }
                else
                {
                    UsageSnapshot err = new UsageSnapshot();
                    err.Status = "error";
                    err.ErrorMessage = message;
                    _usageByAccountId[accountId] = err;
                }
            }
        }

        private AccountProfile UpsertProfileAndSaveCredential(string providerId, ParsedCredential parsed, bool markActive)
        {
            string identityKey = parsed.GetEffectiveIdentityKey();
            AccountProfile existing = FindProfileByIdentity(providerId, identityKey);

            string now = DateTimeOffset.UtcNow.ToString("O");
            if (existing == null)
            {
                List<AccountProfile> same = GetProviderProfilesSorted(providerId);
                existing = new AccountProfile();
                existing.Id = Guid.NewGuid().ToString("N").Substring(0, 12);
                existing.ProviderId = providerId;
                existing.IdentityKey = identityKey;
                existing.ExternalAccountId = parsed.ExternalAccountId ?? string.Empty;
                existing.Email = parsed.Email;
                existing.CanonicalEmail = parsed.CanonicalEmail;
                existing.DisplayName = parsed.DisplayName ?? string.Empty;
                existing.AuthMethod = parsed.AuthMethod ?? string.Empty;
                existing.UserTier = parsed.UserTier ?? string.Empty;
                existing.SortOrder = same.Count;
                existing.AddedAtUtc = now;
                existing.LastSyncedAtUtc = now;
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
                SetActiveAccountIdForProvider(providerId, existing.Id);
            }

            SaveIndex(_index);
            return CloneProfile(existing);
        }

        private void SetBusy(bool busy, string message)
        {
            _isBusy = busy;
            _busyMessage = message ?? string.Empty;
            NotifyChanged();
        }

        private void NotifyChanged()
        {
            Action h = StateChanged;
            if (h != null) h();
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
                        {
                            doc.ActiveAccountIdsByProvider = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        }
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

        private void SaveIndex(VaultIndexDocument doc)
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

        private void SaveSettings(AppSettings settings)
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
    }
}
