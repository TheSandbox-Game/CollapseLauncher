using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Utility;

namespace TheSandbox.Plugin;

internal interface IDistributionSource
{
    Task<long> GetSizeAsync(string directory, GameInstallerKind kind, bool alreadyDownloaded, CancellationToken token);

    Task ApplyAsync(string directory, GameInstallerKind kind, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? progressState, CancellationToken token);

    Task UninstallAsync(string directory, CancellationToken token);

    Task DownloadAssetAsync(string url, Stream target, ReadOnlyMemory<byte> checksum,
        PluginFiles.FileReadProgressDelegate? progress, CancellationToken token);
}

internal static class DistributionAvailability
{
    internal static IDistributionSource Require(IDistributionSource? distribution, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (distribution is not null)
            return distribution;

        bool russian = SharedStatic.PluginLocaleCode.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        throw new InvalidOperationException(russian
            ? "Сервис распространения TheSandbox пока недоступен. Если игра уже установлена, укажите её папку."
            : "TheSandbox distribution service is unavailable. If the game is already installed, select its folder.");
    }
}

[GeneratedComClass]
internal sealed partial class TheSandboxGameInstaller(IGameManager manager, IDistributionSource? distribution)
    : GameInstallerBase(manager), IGameUninstaller
{
    protected override Task<int> InitAsync(CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<int>(token) : Task.FromResult(0);

    protected override Task<long> GetGameSizeAsyncInner(GameInstallerKind kind, CancellationToken token) =>
        GetSizeAsync(kind, false, token);

    protected override Task<long> GetGameDownloadedSizeAsyncInner(GameInstallerKind kind, CancellationToken token) =>
        GetSizeAsync(kind, true, token);

    private async Task<long> GetSizeAsync(GameInstallerKind kind, bool alreadyDownloaded, CancellationToken token)
    {
        var source = DistributionAvailability.Require(distribution, token);
        return await source.GetSizeAsync(EnsureAndGetGamePath(), kind, alreadyDownloaded, token).ConfigureAwait(false);
    }

    protected override Task StartInstallAsyncInner(InstallProgressDelegate? progress, InstallProgressStateDelegate? state,
        CancellationToken token) => ApplyAsync(GameInstallerKind.Install, progress, state, token);

    protected override Task StartUpdateAsyncInner(InstallProgressDelegate? progress, InstallProgressStateDelegate? state,
        CancellationToken token) => ApplyAsync(GameInstallerKind.Update, progress, state, token);

    protected override Task StartPreloadAsyncInner(InstallProgressDelegate? progress, InstallProgressStateDelegate? state,
        CancellationToken token) => ApplyAsync(GameInstallerKind.Preload, progress, state, token);

    private async Task ApplyAsync(GameInstallerKind kind, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? state, CancellationToken token)
    {
        var source = DistributionAvailability.Require(distribution, token);
        await source.ApplyAsync(EnsureAndGetGamePath(), kind, progress, state, token).ConfigureAwait(false);
    }

    protected override async Task UninstallAsyncInner(CancellationToken token)
    {
        var source = DistributionAvailability.Require(distribution, token);
        await source.UninstallAsync(EnsureAndGetGamePath(), token).ConfigureAwait(false);
    }

    public override void Dispose() => IsDisposed = true;
}

[GeneratedComClass]
internal sealed partial class TheSandboxLauncherApi(IDistributionSource? distribution)
    : LauncherApiBase, ILauncherApiMedia, ILauncherApiNews
{
    protected override HttpClient ApiResponseHttpClient { get; set; } = new();

    protected override Task<int> InitAsync(CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<int>(token) : Task.FromResult(0);

    public void GetBackgroundFlag(out LauncherBackgroundFlag result) => result = LauncherBackgroundFlag.None;
    public void GetLogoFlag(out LauncherBackgroundFlag result) => result = LauncherBackgroundFlag.None;
    public void GetBackgroundSpriteFps(out float result) => result = 0;
    public void GetBackgroundEntries(out nint handle, out int count, out bool disposable, out bool allocated) =>
        EmptyEntries(out handle, out count, out disposable, out allocated);
    public void GetLogoOverlayEntries(out nint handle, out int count, out bool disposable, out bool allocated) =>
        EmptyEntries(out handle, out count, out disposable, out allocated);
    public void GetNewsEntries(out nint handle, out int count, out bool disposable, out bool allocated) =>
        EmptyEntries(out handle, out count, out disposable, out allocated);
    public void GetCarouselEntries(out nint handle, out int count, out bool disposable, out bool allocated) =>
        EmptyEntries(out handle, out count, out disposable, out allocated);
    public void GetSocialMediaEntries(out nint handle, out int count, out bool disposable, out bool allocated) =>
        EmptyEntries(out handle, out count, out disposable, out allocated);

    private static void EmptyEntries(out nint handle, out int count, out bool disposable, out bool allocated)
    {
        handle = 0;
        count = 0;
        disposable = false;
        allocated = false;
    }

    protected override async Task DownloadAssetAsyncInner(HttpClient? client, string url, Stream target,
        PluginDisposableMemory<byte> checksum, PluginFiles.FileReadProgressDelegate? progress, CancellationToken token)
    {
        await using (target.ConfigureAwait(false))
        {
            var source = DistributionAvailability.Require(distribution, token);
            byte[] expectedChecksum = checksum.AsSpan().ToArray();
            await source.DownloadAssetAsync(url, target, expectedChecksum, progress, token).ConfigureAwait(false);
            await target.FlushAsync(token).ConfigureAwait(false);
        }
    }
}
