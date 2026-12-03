using System.Reflection;
using System.Security.Cryptography;
using Hi3Helper.Plugin.Core.Management;
using TheSandbox.Plugin.Distribution;

namespace TheSandbox.Plugin.Installation;

internal enum GameInstallationState
{
    NotInstalled, Installed, UpdateAvailable, RepairRequired, Running, Failed
}

internal sealed record GameInstallationStatus(GameInstallationState State, Guid? InstalledRelease = null,
    Guid? AvailableRelease = null);

internal sealed class DistributionInstallation : IDisposable
{
    private readonly DistributionHttpTransport transport;
    private readonly VerifiedDistributionClient client;
    private readonly SharpHdiffPatchApplier patcher = new();
    private readonly SemaphoreSlim operation = new(1, 1);

    internal static DistributionInstallation? Open()
    {
        var settings = typeof(DistributionInstallation).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        string? origin = settings.SingleOrDefault(value => value.Key == "TheSandboxDistributionOrigin")?.Value;
        string? publicKey = settings.SingleOrDefault(value => value.Key == "TheSandboxDistributionPublicKey")?.Value;
        if (string.IsNullOrEmpty(origin) && string.IsNullOrEmpty(publicKey)) return null;
        if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(publicKey) || publicKey.Length > 512 ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var address) || address.AbsolutePath != "/")
            throw new InvalidDataException("The launcher package contains invalid Distribution settings.");

        byte[] key = Convert.FromBase64String(publicKey);
        using var root = ECDsa.Create();
        root.ImportSubjectPublicKeyInfo(key, out int consumed);
        if (consumed != key.Length)
            throw new InvalidDataException("The launcher package contains an invalid Distribution public key.");
        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TheSandbox", "Launcher");
        return new DistributionInstallation(new DistributionHttpTransport(address), root, profile);
    }

    internal DistributionInstallation(DistributionHttpTransport transport, ECDsa key, string profileCache)
    {
        this.transport = transport;
        client = new VerifiedDistributionClient(transport, key, profileCache);
    }

    internal async Task<GameInstallationStatus> GetStatusAsync(string directory, bool locallyInstalled,
        CancellationToken token)
    {
        string root = ManagedInstallationPath.ValidateRoot(directory);
        if (WindowsInstallationProcess.IsRunning(root))
            return new(GameInstallationState.Running);

        var transaction = new InstallationTransaction(GetWorkspace(root));
        var existing = await transaction.ReadInstalledAsync(root, token).ConfigureAwait(false);
        try
        {
            var latest = await client.GetReleaseAsync(token).ConfigureAwait(false);
            Guid release = latest.Files.Manifest.Release.ReleaseId;
            if (existing != null && !locallyInstalled)
                return new(GameInstallationState.RepairRequired, existing.Manifest.Release.ReleaseId, release);
            if (existing == null)
                return new(locallyInstalled ? GameInstallationState.Installed : GameInstallationState.NotInstalled,
                    AvailableRelease: release);
            return new(existing.Manifest.Release.ReleaseId == release ? GameInstallationState.Installed :
                GameInstallationState.UpdateAvailable, existing.Manifest.Release.ReleaseId, release);
        }
        catch (DistributionMetadataUnavailableException)
        {
            return new(existing != null && !locallyInstalled ? GameInstallationState.RepairRequired :
                locallyInstalled ? GameInstallationState.Installed : GameInstallationState.NotInstalled,
                existing?.Manifest.Release.ReleaseId);
        }
    }

    internal async Task<long> EstimateSizeAsync(string directory, CancellationToken token)
    {
        string root = ManagedInstallationPath.ValidateRoot(directory);
        var transaction = new InstallationTransaction(GetWorkspace(root));
        var (plan, _) = await PrepareAsync(root, transaction, token).ConfigureAwait(false);
        return plan.DownloadBytes;
    }

    internal async Task<InstallationVerification> VerifyAsync(string directory, CancellationToken token)
    {
        string root = ManagedInstallationPath.ValidateRoot(directory);
        var transaction = new InstallationTransaction(GetWorkspace(root));
        var installed = await transaction.ReadInstalledAsync(root, token).ConfigureAwait(false);
        if (installed != null)
            return await ManagedInstallation.VerifyManifestAsync(root, installed.Manifest, token).ConfigureAwait(false);

        var release = await client.GetReleaseAsync(token).ConfigureAwait(false);
        return await ManagedInstallation.VerifyAsync(root, release.Files, token).ConfigureAwait(false);
    }

    internal async Task ApplyAsync(string directory, GameInstallerKind kind, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? progressState, CancellationToken token)
    {
        if (kind is not (GameInstallerKind.Install or GameInstallerKind.Update))
            throw new NotSupportedException("TheSandbox does not offer a preload.");

        string root = ManagedInstallationPath.ValidateRoot(directory);
        string workspace = GetWorkspace(root);
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            WindowsInstallationProcess.RequireStopped(root);
            var transaction = new InstallationTransaction(workspace);
            progressState?.Invoke(InstallProgressState.Verify);
            var (plan, previous) = await PrepareAsync(root, transaction, token).ConfigureAwait(false);
            if (previous == null && plan.Files.All(file => file.KeepInPlace))
            {
                await transaction.AdoptAsync(root, plan.Release, token, client.AcquireCommitPermitAsync).ConfigureAwait(false);
            }
            else
            {
                var stageProgress = new StageProgress(plan.DownloadBytes, progress, progressState);
                var staged = await new InstallationStager(transport, workspace, patcher)
                    .StageAsync(plan, token, stageProgress).ConfigureAwait(false);
                progressState?.Invoke(kind == GameInstallerKind.Update ? InstallProgressState.Updating : InstallProgressState.Install);
                await transaction.ApplyAsync(staged, token, client.AcquireCommitPermitAsync).ConfigureAwait(false);
            }
            progressState?.Invoke(InstallProgressState.Completed);
        }
        finally { operation.Release(); }
    }

    internal async Task UninstallAsync(string directory, CancellationToken token)
    {
        string root = ManagedInstallationPath.ValidateRoot(directory);
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await new InstallationTransaction(GetWorkspace(root)).UninstallAsync(root, token).ConfigureAwait(false);
        }
        finally { operation.Release(); }
    }

    private async Task<(InstallationPlan Plan, InstalledInstallation? Previous)> PrepareAsync(string root,
        InstallationTransaction transaction, CancellationToken token)
    {
        var installed = await transaction.ReadInstalledAsync(root, token).ConfigureAwait(false);
        var release = await client.GetReleaseAsync(token).ConfigureAwait(false);
        var target = await ManagedInstallation.VerifyAsync(root, release.Files, token,
            hashChangedSizeFiles: installed != null).ConfigureAwait(false);
        var previous = installed == null ? null : installed.Manifest.Release.ReleaseId == release.Files.Manifest.Release.ReleaseId
            ? target : await ManagedInstallation.VerifyManifestAsync(root, installed.Manifest, token, observations: target)
                .ConfigureAwait(false);
        return (InstallationPlanner.Create(release, target, previous, patcher), installed);
    }

    internal static string GetWorkspace(string root)
    {
        string? parent = Path.GetDirectoryName(root);
        if (parent == null || string.Equals(Path.GetFileName(root), ".TheSandbox.Launcher", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a folder for the game within a local drive.");
        return ManagedInstallationPath.ValidateRoot(Path.Combine(parent, ".TheSandbox.Launcher"));
    }

    public void Dispose()
    {
        transport.Dispose();
        operation.Dispose();
    }

    private sealed class StageProgress(long totalBytes, InstallProgressDelegate? progress,
        InstallProgressStateDelegate? state) : IProgress<InstallationStageProgress>
    {
        private InstallProgressState lastState;
        private long downloaded;
        private long currentObjectBytes;
        private string? currentPath;

        public void Report(InstallationStageProgress value)
        {
            var phase = value.Phase switch
            {
                InstallationStagePhase.Downloading or InstallationStagePhase.UsingFullObject => InstallProgressState.Download,
                InstallationStagePhase.ApplyingPatch => InstallProgressState.Updating,
                _ => InstallProgressState.Verify
            };
            if (phase != lastState)
            {
                lastState = phase;
                state?.Invoke(phase);
            }

            if (currentPath != value.Path || value.Phase == InstallationStagePhase.UsingFullObject)
            {
                downloaded = checked(downloaded + currentObjectBytes);
                currentObjectBytes = 0;
                currentPath = value.Path;
            }
            currentObjectBytes = Math.Max(currentObjectBytes, value.ObjectBytes);
            long totalDownloaded = checked(downloaded + currentObjectBytes);
            var snapshot = new InstallProgress
            {
                DownloadedBytes = totalDownloaded,
                TotalBytesToDownload = Math.Max(totalBytes, totalDownloaded),
                DownloadedCount = value.VerifiedFiles,
                TotalCountToDownload = value.TotalFiles,
                StateCount = value.VerifiedFiles,
                TotalStateToComplete = value.TotalFiles
            };
            progress?.Invoke(in snapshot);
        }
    }
}
