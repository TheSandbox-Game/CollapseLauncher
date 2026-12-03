using System.Security.Cryptography;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Plugin.Distribution;

namespace TheSandbox.Plugin.Installation;

internal enum InstallationStagePhase { Preparing, Downloading, ApplyingPatch, UsingFullObject, Verified }

internal readonly record struct InstallationStageProgress(InstallationStagePhase Phase, string Path,
    int VerifiedFiles, int TotalFiles, long ObjectBytes = 0);

internal sealed record StagedInstallation(InstallationPlan Plan, string OperationDirectory, string FilesDirectory,
    IReadOnlyList<ManifestFile> Files);

internal sealed class InstallationStager(DistributionHttpTransport transport, string privateDirectory,
    IInstallationPatchApplier? applier = null)
{
    private const int CopyBufferBytes = 128 * 1024;
    private const long MinimumDiskReserve = 64L << 20;

    internal async Task<StagedInstallation> StageAsync(InstallationPlan plan, CancellationToken token,
        IProgress<InstallationStageProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        token.ThrowIfCancellationRequested();
        string live = ManagedInstallationPath.ValidateRoot(plan.RootPath);
        string workspace = ManagedInstallationPath.ValidateRoot(privateDirectory);
        if (IsInside(workspace, live) || IsInside(live, workspace) ||
            !string.Equals(Path.GetPathRoot(live), Path.GetPathRoot(workspace), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installation staging requires a separate private directory on the installation volume.");

        using var security = InstallationWorkspaceSecurity.Open(workspace);
        security.EnsureChildDirectory(Path.Combine(workspace, "operations"));
        security.EnsureChildDirectory(Path.Combine(workspace, "objects"));
        security.EnsureChildDirectory(Path.Combine(workspace, "objects", "files"));
        security.EnsureChildDirectory(Path.Combine(workspace, "objects", "patches"));
        using FileStream lease = await AcquireAsync(workspace, token).ConfigureAwait(false);
        var storage = new InstallationStagingStorage(workspace, transport);
        RequireFreeSpace(workspace, plan.StagedFileBytes);
        string operation = Path.Combine(workspace, "operations", Guid.NewGuid().ToString("N"));
        string filesDirectory = ManagedInstallationPath.ValidateRoot(Path.Combine(operation, "files"));
        try
        {
            Directory.CreateDirectory(filesDirectory);
            var actual = new List<ManifestFile>();
            var preparedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            int total = plan.Files.Count(entry => !entry.KeepInPlace);
            foreach (var entry in plan.Files)
            {
                token.ThrowIfCancellationRequested();
                if (entry.KeepInPlace)
                    continue;

                ManifestFile file = entry.File;
                string destination = ManagedInstallationPath.ResolveFile(filesDirectory, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                void Report(InstallationStagePhase phase, long bytes = 0) =>
                    progress?.Report(new InstallationStageProgress(phase, file.Path, actual.Count, total, bytes));

                Report(InstallationStagePhase.Preparing);
                bool prepared = preparedPaths.TryGetValue(file.Sha256, out string? stagedSource) &&
                    await TryCopyAsync(filesDirectory, stagedSource, destination, file.Size, file.Sha256,
                        requireDestinationSpace: true, token).ConfigureAwait(false);
                if (!prepared && entry.Action == InstallationAction.UsePatch)
                {
                    string cached = InstallationStagingStorage.FullObjectPath(file.Sha256);
                    InstallationWorkspaceSecurity.RequireFileIfPresent(storage.Resolve(cached));
                    prepared = await TryCopyAsync(workspace, cached, destination, file.Size, file.Sha256,
                        requireDestinationSpace: true, token).ConfigureAwait(false);
                }

                if (!prepared)
                    prepared = entry.Action switch
                    {
                        InstallationAction.UseLocal => await TryCopyAsync(live, entry.SourcePath!, destination,
                            file.Size, file.Sha256, requireDestinationSpace: true, token).ConfigureAwait(false),
                        InstallationAction.UsePatch => await TryApplyPatchAsync(live, operation, storage, entry,
                            destination, Report, token).ConfigureAwait(false),
                        InstallationAction.DownloadFull => false,
                        _ => throw new InvalidDataException("Unrecognized installation action.")
                    };

                if (!prepared)
                {
                    if (entry.Action != InstallationAction.DownloadFull)
                        Report(InstallationStagePhase.UsingFullObject);

                    string cached = await storage.EnsureObjectAsync(DistributionObjectKind.File, file.Sha256, file.Size,
                        file.Size, bytes => Report(InstallationStagePhase.Downloading, bytes), token).ConfigureAwait(false);
                    if (!await TryCopyAsync(workspace, cached, destination, file.Size, file.Sha256,
                            requireDestinationSpace: true, token).ConfigureAwait(false))
                        throw new InvalidDataException("A previously verified object changed while preparing the installation.");
                }

                if (!await IsVerifiedAsync(destination, file.Size, file.Sha256, token).ConfigureAwait(false))
                    throw new InvalidDataException("A staged file does not match the signed manifest.");

                actual.Add(file);
                preparedPaths.TryAdd(file.Sha256, file.Path);
                Report(InstallationStagePhase.Verified);
            }

            token.ThrowIfCancellationRequested();
            return new StagedInstallation(plan, operation, filesDirectory, actual.AsReadOnly());
        }
        catch
        {
            // Only this generated operation directory is removed. Object parts remain resumable across operations.
            try { Directory.Delete(ManagedInstallationPath.ValidateRoot(operation), recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            throw;
        }
    }

    private async Task<bool> TryApplyPatchAsync(string live, string operation, InstallationStagingStorage storage,
        PlannedInstallationFile entry, string destination, Action<InstallationStagePhase, long> report, CancellationToken token)
    {
        ManifestPatch patch = entry.Patch!;
        if (applier is null || !applier.Supports(patch))
            return false;

        string scratch = ManagedInstallationPath.ValidateRoot(Path.Combine(operation, "patch-work"));
        Directory.CreateDirectory(scratch);
        string source = ManagedInstallationPath.ResolveFile(scratch, "source.bin");
        string output = ManagedInstallationPath.ResolveFile(scratch, "output.bin");
        try
        {
            RequireFreeSpace(scratch, checked(patch.SourceSize + patch.TargetSize));
            if (!await TryCopyAsync(live, entry.SourcePath!, source, patch.SourceSize, patch.SourceHash,
                    requireDestinationSpace: false, token).ConfigureAwait(false))
                return false;

            string cached = await storage.EnsureObjectAsync(DistributionObjectKind.Patch, patch.PatchHash, patch.PatchSize,
                patch.TargetSize, bytes => report(InstallationStagePhase.Downloading, bytes), token).ConfigureAwait(false);
            string patchObject = storage.Resolve(cached);
            using FileStream? original = ManagedInstallationPath.OpenForVerification(source);
            using FileStream? delta = ManagedInstallationPath.OpenForVerification(patchObject);
            if (!await IsVerifiedAsync(original, patch.SourceSize, patch.SourceHash, token).ConfigureAwait(false))
                return false;
            if (!await IsVerifiedAsync(delta, patch.PatchSize, patch.PatchHash, token).ConfigureAwait(false))
                throw new InvalidDataException("A previously verified patch changed during staging.");

            report(InstallationStagePhase.ApplyingPatch, 0);
            bool applied = await applier.TryApplyAsync(patch, source, patchObject, output, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!applied || !await IsVerifiedAsync(output, patch.TargetSize, patch.TargetHash, token).ConfigureAwait(false))
                return false;

            File.Move(output, destination);
            return true;
        }
        finally
        {
            DeleteScratch(source);
            DeleteScratch(output);
        }
    }

    private static void DeleteScratch(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<bool> TryCopyAsync(string sourceRoot, string sourceRelative, string destination,
        long length, string hash, bool requireDestinationSpace, CancellationToken token)
    {
        string source = ManagedInstallationPath.ResolveFile(sourceRoot, sourceRelative);
        using FileStream? from = ManagedInstallationPath.OpenForVerification(source);
        if (!await IsVerifiedAsync(from, length, hash, token).ConfigureAwait(false))
            return false;

        if (requireDestinationSpace)
            RequireFreeSpace(destination, length);
        from!.Position = 0;
        using var to = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            CopyBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await from.CopyToAsync(to, CopyBufferBytes, token).ConfigureAwait(false);
        await to.FlushAsync(token).ConfigureAwait(false);
        return true;
    }

    internal static async Task<bool> IsVerifiedAsync(string path, long length, string hash, CancellationToken token)
    {
        using FileStream? stream = ManagedInstallationPath.OpenForVerification(path);
        return await IsVerifiedAsync(stream, length, hash, token).ConfigureAwait(false);
    }

    private static async Task<bool> IsVerifiedAsync(FileStream? stream, long length, string hash, CancellationToken token) =>
        stream is not null && stream.Length == length &&
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)) == hash;

    internal static void RequireFreeSpace(string path, long additionalBytes)
    {
        long available = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace;
        if (additionalBytes < 0 || available < MinimumDiskReserve || additionalBytes > available - MinimumDiskReserve)
            throw new IOException("There is insufficient free space to prepare the installation.");
    }

    private static async Task<FileStream> AcquireAsync(string root, CancellationToken token)
    {
        string path = ManagedInstallationPath.ResolveFile(root, "staging.lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                InstallationWorkspaceSecurity.RequireFileIfPresent(path);
                return InstallationWorkspaceSecurity.OpenPrivateFile(path, FileMode.OpenOrCreate, 4096, FileOptions.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            }
        }
    }

    private static bool IsInside(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
