using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Models;

namespace AntigravitySwitcher.Providers
{
    public sealed class UpcomingAgentProvider : IAgentProvider
    {
        private readonly string _id;
        private readonly string _displayName;
        private readonly string _shortName;
        private readonly string _shortTag;
        private readonly string _description;

        public UpcomingAgentProvider(string id, string displayName, string shortName, string shortTag, string description)
        {
            _id = id;
            _displayName = displayName;
            _shortName = shortName;
            _shortTag = shortTag;
            _description = description;
        }

        public string Id { get { return _id; } }
        public string DisplayName { get { return _displayName; } }
        public string ShortName { get { return _shortName; } }
        public string ShortTag { get { return _shortTag; } }
        public string Description { get { return _description; } }
        public bool IsImplemented { get { return false; } }
        public bool SupportsCliIsolation { get { return false; } }
        public bool RequiresLiveSessionForLogin { get { return false; } }
        public string TargetCredentialName { get { return string.Empty; } }
        public string WatchFilePath { get { return string.Empty; } }

        public ProviderEnvironmentStatus DetectEnvironment()
        {
            return new ProviderEnvironmentStatus { ProviderId = _id, ProviderDisplayName = _displayName };
        }
        public byte[] ReadActiveCredentialBytes() { return null; }
        public void WriteActiveCredentialBytes(byte[] rawBytes) { throw new NotSupportedException(_displayName + " support is planned for a future update."); }
        public void ClearActiveCredential() { }
        public ParsedCredential ParseAndValidateCredential(byte[] rawBytes) { throw new NotSupportedException(_displayName + " support is planned for a future update."); }
        public Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus) { return Task.FromResult(false); }
        public void LaunchDesktopApp() { }
        public Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus) { throw new NotSupportedException(_displayName + " support is planned for a future update."); }
        public Task<UsageSnapshot> FetchUsageAsync(byte[] rawCredentialBytes, string expectedIdentityKey, CancellationToken ct, Action<byte[]> onRefreshedCredential) { return Task.FromResult(new UsageSnapshot()); }
    }

    /// <summary>
    /// Modular multi-agent provider registry:
    /// Active: Antigravity Desktop, Codex Desktop, Qoder Desktop.
    /// Planned: WorkBuddy, OpenCode.
    /// </summary>
    public sealed class ProviderRegistry
    {
        private readonly List<IAgentProvider> _providers = new List<IAgentProvider>();
        private readonly Dictionary<string, IAgentProvider> _byId = new Dictionary<string, IAgentProvider>(StringComparer.OrdinalIgnoreCase);

        public ProviderRegistry(IAgentProvider antigravity, IAgentProvider codex, IAgentProvider qoder)
        {
            Register(antigravity ?? new AntigravityDesktopProvider());
            Register(codex ?? new CodexDesktopProvider());
            Register(qoder ?? new QoderDesktopProvider());
            Register(new UpcomingAgentProvider("workbuddy", "WorkBuddy", "WorkBuddy", "WB", "Planned for a future update."));
            Register(new UpcomingAgentProvider("opencode", "OpenCode", "OpenCode", "OC", "Planned for a future update."));
        }

        public static ProviderRegistry CreateDefault()
        {
            return new ProviderRegistry(
                new AntigravityDesktopProvider(),
                new CodexDesktopProvider(),
                new QoderDesktopProvider());
        }

        public void Register(IAgentProvider provider)
        {
            if (provider == null) throw new ArgumentNullException("provider");
            _providers.Add(provider);
            _byId[provider.Id] = provider;
        }

        public IAgentProvider Primary { get { return _providers[0]; } }
        public IReadOnlyList<IAgentProvider> All { get { return _providers.AsReadOnly(); } }

        public IReadOnlyList<IAgentProvider> Implemented
        {
            get { return _providers.Where(p => p.IsImplemented).ToList().AsReadOnly(); }
        }

        public IAgentProvider GetById(string id)
        {
            IAgentProvider p;
            return !string.IsNullOrEmpty(id) && _byId.TryGetValue(id, out p) ? p : null;
        }
    }
}
