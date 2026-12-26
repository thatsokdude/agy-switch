using System;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Models;

namespace AntigravitySwitcher.Providers
{
    public interface IAgentProvider
    {
        string Id { get; }
        string DisplayName { get; }
        string ShortName { get; }
        string ShortTag { get; }
        string Description { get; }
        bool IsImplemented { get; }
        bool SupportsCliIsolation { get; }
        bool RequiresLiveSessionForLogin { get; }
        string TargetCredentialName { get; }
        string WatchFilePath { get; }

        ProviderEnvironmentStatus DetectEnvironment();
        byte[] ReadActiveCredentialBytes();
        void WriteActiveCredentialBytes(byte[] rawBytes);
        void ClearActiveCredential();
        ParsedCredential ParseAndValidateCredential(byte[] rawBytes);

        Task<bool> CloseDesktopAppAsync(CancellationToken ct, Action<string> onStatus);
        void LaunchDesktopApp();

        Task<byte[]> LoginNewAccountAsync(CancellationToken ct, Action<string> onLoginUrl, Action<string> onStatus);
        Task<UsageSnapshot> FetchUsageAsync(byte[] rawCredentialBytes, string expectedIdentityKey, CancellationToken ct, Action<byte[]> onRefreshedCredential);
    }
}
