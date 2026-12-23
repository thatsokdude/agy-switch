using System;
using System.Collections.Generic;

namespace AntigravitySwitcher.Models
{
    public sealed class AccountProfile
    {
        public string Id { get; set; }
        public string ProviderId { get; set; }
        public string IdentityKey { get; set; }
        public string ExternalAccountId { get; set; }
        public string Email { get; set; }
        public string CanonicalEmail { get; set; }
        public string DisplayName { get; set; }
        public string Note { get; set; }
        public string AuthMethod { get; set; }
        public string UserTier { get; set; }
        public int SortOrder { get; set; }
        public string AddedAtUtc { get; set; }
        public string LastUsedAtUtc { get; set; }
        public string LastSyncedAtUtc { get; set; }

        public AccountProfile()
        {
            Id = string.Empty;
            ProviderId = "antigravity-desktop";
            IdentityKey = string.Empty;
            ExternalAccountId = string.Empty;
            Email = string.Empty;
            CanonicalEmail = string.Empty;
            DisplayName = string.Empty;
            Note = string.Empty;
            AuthMethod = string.Empty;
            UserTier = string.Empty;
            AddedAtUtc = string.Empty;
            LastUsedAtUtc = string.Empty;
            LastSyncedAtUtc = string.Empty;
        }

        public string GetEffectiveIdentityKey()
        {
            if (!string.IsNullOrWhiteSpace(IdentityKey))
            {
                return IdentityKey.Trim().ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(CanonicalEmail))
            {
                return CanonicalEmail.Trim().ToLowerInvariant();
            }
            return (Email ?? string.Empty).Trim().ToLowerInvariant();
        }

        public string GetPreferredTitle()
        {
            if (!string.IsNullOrWhiteSpace(Note))
            {
                return Note.Trim();
            }
            if (!string.IsNullOrWhiteSpace(Email))
            {
                return Email.Trim();
            }
            if (!string.IsNullOrWhiteSpace(DisplayName))
            {
                return DisplayName.Trim();
            }
            return Id;
        }

        public string GetInitials()
        {
            string source = !string.IsNullOrWhiteSpace(Note)
                ? Note.Trim()
                : (!string.IsNullOrWhiteSpace(DisplayName)
                    ? DisplayName.Trim()
                    : (!string.IsNullOrWhiteSpace(Email) ? Email.Trim() : "AG"));

            int at = source.IndexOf('@');
            if (at > 0)
            {
                source = source.Substring(0, at);
            }

            string[] parts = source.Split(new[] { ' ', '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return ("" + char.ToUpperInvariant(parts[0][0]) + char.ToUpperInvariant(parts[1][0]));
            }
            if (source.Length >= 2)
            {
                return ("" + char.ToUpperInvariant(source[0]) + char.ToUpperInvariant(source[1]));
            }
            if (source.Length == 1)
            {
                return ("" + char.ToUpperInvariant(source[0]));
            }
            return "AG";
        }
    }

    public sealed class QuotaBucket
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Window { get; set; } // "5h" or "weekly"
        public double RemainingFraction { get; set; } // 0.0 .. 1.0
        public bool Disabled { get; set; }
        public string ResetTimeUtc { get; set; }
        public string Description { get; set; }

        public int RemainingPercent
        {
            get
            {
                double clamped = Math.Max(0.0, Math.Min(1.0, RemainingFraction));
                return (int)Math.Round(clamped * 100.0);
            }
        }
    }

    public sealed class QuotaGroup
    {
        public string Name { get; set; }
        public string ShortName { get; set; }
        public string Description { get; set; }
        public QuotaBucket FiveHour { get; set; }
        public QuotaBucket Weekly { get; set; }

        public QuotaGroup()
        {
            Name = string.Empty;
            ShortName = string.Empty;
            Description = string.Empty;
        }
    }

    public sealed class UsageSnapshot
    {
        public string Status { get; set; } // "idle", "loading", "ok", "stale", "info", "error"
        public string ErrorMessage { get; set; }
        public string InfoLine { get; set; }
        public string PlanType { get; set; }
        public DateTimeOffset? FetchedAtUtc { get; set; }
        public List<QuotaGroup> Groups { get; set; }

        public UsageSnapshot()
        {
            Status = "idle";
            ErrorMessage = string.Empty;
            InfoLine = string.Empty;
            PlanType = string.Empty;
            Groups = new List<QuotaGroup>();
        }

        public QuotaGroup GetPrimaryGroup()
        {
            if (Groups == null || Groups.Count == 0) return null;
            foreach (QuotaGroup g in Groups)
            {
                if (g.Name != null && g.Name.IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return g;
                }
            }
            return Groups[0];
        }

        public int? GetPreferredPercent(string windowPreference)
        {
            QuotaGroup primary = GetPrimaryGroup();
            if (primary == null) return null;

            bool preferFiveHour = !string.Equals(windowPreference, "weekly", StringComparison.OrdinalIgnoreCase);
            if (preferFiveHour)
            {
                if (primary.FiveHour != null && !primary.FiveHour.Disabled)
                {
                    return primary.FiveHour.RemainingPercent;
                }
                if (primary.Weekly != null && !primary.Weekly.Disabled)
                {
                    return primary.Weekly.RemainingPercent;
                }
            }
            else
            {
                if (primary.Weekly != null && !primary.Weekly.Disabled)
                {
                    return primary.Weekly.RemainingPercent;
                }
                if (primary.FiveHour != null && !primary.FiveHour.Disabled)
                {
                    return primary.FiveHour.RemainingPercent;
                }
            }
            return null;
        }
    }

    public sealed class AppSettings
    {
        public string Theme { get; set; } // "system", "light", "dark"
        public string LastSelectedProviderId { get; set; }
        public bool LaunchAtLogin { get; set; }
        public bool ShowTrayPercentage { get; set; }
        public string StatusBarUsageWindow { get; set; } // "fiveHour" or "weekly"
        public bool ShowFiveHourUsage { get; set; }
        public bool AutoRestartDesktopApp { get; set; }
        public bool ConfirmBeforeSwitch { get; set; }
        public int LowUsageThresholdPercent { get; set; } // 0 = off, else 10/15/20/25

        public AppSettings()
        {
            Theme = "system";
            LastSelectedProviderId = "antigravity-desktop";
            LaunchAtLogin = false;
            ShowTrayPercentage = true;
            StatusBarUsageWindow = "fiveHour";
            ShowFiveHourUsage = true;
            AutoRestartDesktopApp = true;
            ConfirmBeforeSwitch = false; // 1-click instant switch by default
            LowUsageThresholdPercent = 15;
        }
    }

    public sealed class AccountRowView
    {
        public AccountProfile Profile { get; set; }
        public bool IsActive { get; set; }
        public UsageSnapshot Usage { get; set; }
    }

    public sealed class ProviderEnvironmentStatus
    {
        public string ProviderId { get; set; }
        public string ProviderDisplayName { get; set; }

        public bool DesktopAppInstalled { get; set; }
        public string DesktopAppPath { get; set; }
        public string DesktopAppVersion { get; set; }
        public bool DesktopAppRunning { get; set; }
        public bool SelfHostedInsideDesktopApp { get; set; }

        public bool CliInstalled { get; set; }
        public string CliPath { get; set; }
        public string CliVersion { get; set; }
        public bool SupportsBrowserLogin { get; set; }
        public bool SupportsUsageQuery { get; set; }
        public bool CliIsolatedFromDesktop { get; set; }

        public bool ActiveDesktopCredentialFound { get; set; }
        public string ActiveDesktopIdentityKey { get; set; }
        public string ActiveDesktopExternalId { get; set; }
        public string ActiveDesktopEmail { get; set; }
        public string ActiveDesktopCanonicalEmail { get; set; }
        public string ActiveDesktopDisplayName { get; set; }
        public string ActiveDesktopAuthMethod { get; set; }
        public string ActiveDesktopUserTier { get; set; }
        public int ActiveDesktopPayloadBytes { get; set; }

        public ProviderEnvironmentStatus()
        {
            ProviderId = string.Empty;
            ProviderDisplayName = string.Empty;
            DesktopAppPath = string.Empty;
            DesktopAppVersion = string.Empty;
            CliPath = string.Empty;
            CliVersion = string.Empty;
            ActiveDesktopIdentityKey = string.Empty;
            ActiveDesktopExternalId = string.Empty;
            ActiveDesktopEmail = string.Empty;
            ActiveDesktopCanonicalEmail = string.Empty;
            ActiveDesktopDisplayName = string.Empty;
            ActiveDesktopAuthMethod = string.Empty;
            ActiveDesktopUserTier = string.Empty;
        }
    }

    public sealed class ProviderSummaryItem
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string ShortName { get; set; }
        public bool IsImplemented { get; set; }
        public int AccountCount { get; set; }
        public bool DesktopInstalled { get; set; }
        public string ActiveEmail { get; set; }
    }

    public sealed class SwitcherSnapshot
    {
        public string ActiveProviderId { get; set; }
        public string ActiveProviderName { get; set; }
        public string ActiveProviderShortName { get; set; }
        public string ActiveProviderTargetName { get; set; }
        public List<ProviderSummaryItem> Providers { get; set; }
        public List<AccountRowView> Accounts { get; set; }
        public List<AccountRowView> AllAccounts { get; set; }
        public string ActiveAccountId { get; set; }
        public bool ActiveIdentityConfirmed { get; set; }
        public string UnregisteredLiveEmail { get; set; }
        public ProviderEnvironmentStatus Environment { get; set; }
        public AppSettings Settings { get; set; }
        public bool IsBusy { get; set; }
        public bool IsAddingAccount { get; set; }
        public string BusyMessage { get; set; }
        public string PendingLoginUrl { get; set; }
        public string ErrorMessage { get; set; }
        public string StatusMessage { get; set; }

        public SwitcherSnapshot()
        {
            ActiveProviderId = "antigravity-desktop";
            ActiveProviderName = "Antigravity Desktop";
            ActiveProviderShortName = "Antigravity";
            ActiveProviderTargetName = "gemini:antigravity-unified";
            Providers = new List<ProviderSummaryItem>();
            Accounts = new List<AccountRowView>();
            AllAccounts = new List<AccountRowView>();
            ActiveAccountId = string.Empty;
            UnregisteredLiveEmail = string.Empty;
            Environment = new ProviderEnvironmentStatus();
            Settings = new AppSettings();
            BusyMessage = string.Empty;
            PendingLoginUrl = string.Empty;
            ErrorMessage = string.Empty;
            StatusMessage = string.Empty;
        }
    }

    public sealed class ParsedCredential
    {
        public string IdentityKey { get; set; }
        public string ExternalAccountId { get; set; }
        public string Email { get; set; }
        public string CanonicalEmail { get; set; }
        public string DisplayName { get; set; }
        public string AuthMethod { get; set; }
        public string UserTier { get; set; }
        public string ExpiresAtUtc { get; set; }
        public bool Unified { get; set; }
        public string WriterId { get; set; }
        public bool HasRefreshToken { get; set; }
        public byte[] NormalizedRawBytes { get; set; }

        public string GetEffectiveIdentityKey()
        {
            if (!string.IsNullOrWhiteSpace(IdentityKey))
            {
                return IdentityKey.Trim().ToLowerInvariant();
            }
            return (CanonicalEmail ?? Email ?? string.Empty).Trim().ToLowerInvariant();
        }
    }

    public sealed class SwitchOutcome
    {
        public bool Succeeded { get; set; }
        public bool DesktopRestarted { get; set; }
        public bool ManualRestartRequired { get; set; }
        public string Message { get; set; }
    }

    public sealed class VaultIndexDocument
    {
        public int SchemaVersion { get; set; }
        public string ActiveAccountId { get; set; }
        public Dictionary<string, string> ActiveAccountIdsByProvider { get; set; }
        public List<AccountProfile> Accounts { get; set; }

        public VaultIndexDocument()
        {
            SchemaVersion = 2;
            ActiveAccountId = string.Empty;
            ActiveAccountIdsByProvider = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Accounts = new List<AccountProfile>();
        }
    }
}
