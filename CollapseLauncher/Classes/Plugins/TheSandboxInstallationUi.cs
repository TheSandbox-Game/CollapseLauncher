using Hi3Helper.Plugin.Core.Utility;
using System;
using System.Threading;
using System.Threading.Tasks;
using TheSandbox.Plugin.Installation;

namespace CollapseLauncher.Plugins;

internal static class TheSandboxInstallationUi
{
    internal static bool IsConfigured(ITheSandboxGameInstallation installation)
    {
        installation.IsDistributionConfigured(out int configured);
        return configured != 0;
    }

    internal static Task<int> RefreshAsync(ITheSandboxGameInstallation installation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Guid id = Guid.NewGuid();
        installation.RefreshInstallationAsync(in id, out nint result);
        return AwaitAsync(installation, id, result, token);
    }

    internal static Task<int> VerifyAsync(ITheSandboxGameInstallation installation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Guid id = Guid.NewGuid();
        installation.VerifyInstallationAsync(in id, out nint result);
        return AwaitAsync(installation, id, result, token);
    }

    internal static async Task<IDisposable> PrepareLaunchAsync(ITheSandboxGameInstallation installation,
        string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Guid lease = Guid.NewGuid();
        Guid id = Guid.NewGuid();
        installation.PrepareLaunchAsync(directory, in lease, in id, out nint result);
        try
        {
            await AwaitAsync(installation, id, result, token);
            return new LaunchLease(installation, lease);
        }
        catch
        {
            installation.ReleaseLaunch(in lease);
            throw;
        }
    }

    private static async Task<int> AwaitAsync(ITheSandboxGameInstallation installation, Guid id, nint result,
        CancellationToken token)
    {
        using var cancellation = token.UnsafeRegister(_ => installation.CancelInstallationRequest(in id), null);
        int value = await result.AsTask<int>();
        token.ThrowIfCancellationRequested();
        return value;
    }

    private sealed class LaunchLease(ITheSandboxGameInstallation installation, Guid lease) : IDisposable
    {
        public void Dispose() => installation.ReleaseLaunch(in lease);
    }
}
