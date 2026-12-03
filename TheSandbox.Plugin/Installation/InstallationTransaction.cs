using System.Security.Cryptography;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;
using TheSandbox.Plugin.Distribution;

namespace TheSandbox.Plugin.Installation;

internal enum InstallationTransactionPhase { JournalWritten, FileApplied, Committed }

internal sealed record InstallationUninstallResult(bool WasManaged, int RemovedFiles, int PreservedFiles);

internal sealed class InstallationTransaction(string workspace,
    Action<InstallationTransactionPhase, int>? observe = null)
{
    internal async Task<InstalledInstallation?> ReadInstalledAsync(string gameRoot, CancellationToken token)
    {
        var state = OpenState(gameRoot);
        using var lease = await state.AcquireAsync(token).ConfigureAwait(false);
        await RecoverLockedAsync(state, token, requireCleanup: false).ConfigureAwait(false);
        return (await state.ReadReceiptAsync(token).ConfigureAwait(false))?.Installation;
    }

    internal async Task<bool> RecoverAsync(string gameRoot, CancellationToken token)
    {
        var state = OpenState(gameRoot);
        using var lease = await state.AcquireAsync(token).ConfigureAwait(false);
        return await RecoverLockedAsync(state, token).ConfigureAwait(false);
    }

    /// <summary>Acquire before starting the game and hold until Process.Start returns.</summary>
    internal async Task<IDisposable> AcquireLaunchPermitAsync(string gameRoot, CancellationToken token)
    {
        var state = OpenState(gameRoot);
        IDisposable lease;
        try { lease = await state.AcquireAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !state.HasTransactionDirectory())
        {
            token.ThrowIfCancellationRequested();
            return UnmanagedLaunchPermit.Instance;
        }
        try
        {
            state.ValidateReceiptAccess();
            await RecoverLockedAsync(state, token, requireCleanup: false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal async Task<InstalledInstallation> AdoptAsync(string gameRoot, VerifiedDistributionRelease release,
        CancellationToken token, Func<VerifiedDistributionRelease, CancellationToken, Task<IDisposable>>? authorizeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        VerifiedFileManifest files = release.Files;
        var state = OpenState(gameRoot);
        using var lease = await state.AcquireAsync(token).ConfigureAwait(false);
        await RecoverLockedAsync(state, token).ConfigureAwait(false);
        var existing = await state.ReadReceiptAsync(token).ConfigureAwait(false);
        if (existing?.Installation is not null)
            throw new InvalidOperationException("The installation is already managed.");

        var check = await ManagedInstallation.VerifyAsync(state.Root, files, token).ConfigureAwait(false);
        if (!check.IsComplete) throw new InvalidDataException("The installation does not match the verified release.");
        token.ThrowIfCancellationRequested();
        var installed = new InstalledInstallation(state.Root, Guid.NewGuid(), files.Manifest, release.Publication.Checkpoint);
        using var permission = authorizeCommit == null ? null : await authorizeCommit(release, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await state.WriteInstalledAsync(installed).ConfigureAwait(false);
        return installed;
    }

    internal async Task<InstalledInstallation> ApplyAsync(StagedInstallation staged, CancellationToken token,
        Func<VerifiedDistributionRelease, CancellationToken, Task<IDisposable>>? authorizeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(staged);
        token.ThrowIfCancellationRequested();
        var state = OpenState(staged.Plan.RootPath);
        using var lease = await state.AcquireAsync(token).ConfigureAwait(false);
        await RecoverLockedAsync(state, token).ConfigureAwait(false);
        var receipt = await state.ReadReceiptAsync(token).ConfigureAwait(false);
        var previous = receipt?.Installation;
        Guid stageId = ValidateStage(state, staged);
        try
        {
            var release = staged.Plan.Release;
            FileManifest target = release.Files.Manifest;
            ValidateVersion(previous, release.Publication.Checkpoint);
            List<InstallationChange> changes = await PlanChangesAsync(state, stageId, staged, previous, token).ConfigureAwait(false);
            var journal = new InstallationJournal(Guid.NewGuid(), stageId, receipt?.TransactionId, state.Root,
                target.Release.ReleaseId, changes.AsReadOnly());
            var installed = new InstalledInstallation(state.Root, journal.Id, target, release.Publication.Checkpoint);

            await RunJournalAsync(state, journal, async () =>
            {
                var final = await ManagedInstallation.VerifyAsync(state.Root, release.Files, token).ConfigureAwait(false);
                if (!final.IsComplete) throw new InvalidDataException("The prepared files did not produce the verified installation.");
                WindowsInstallationProcess.RequireStopped(state.Root);
                using var permission = authorizeCommit == null ? null : await authorizeCommit(release, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await state.WriteInstalledAsync(installed).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            return installed;
        }
        finally
        {
            try
            {
                // Recovery owns any staging directory referenced by the durable journal.
                var active = await state.ReadJournalAsync(CancellationToken.None).ConfigureAwait(false);
                if (active?.StageId != stageId) CleanStage(state, stageId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Retain private files if their ownership cannot be checked.
            }
        }
    }

    internal async Task<InstallationUninstallResult> UninstallAsync(string gameRoot, CancellationToken token)
    {
        var state = OpenState(gameRoot);
        using var lease = await state.AcquireAsync(token).ConfigureAwait(false);
        await RecoverLockedAsync(state, token).ConfigureAwait(false);
        var receipt = await state.ReadReceiptAsync(token).ConfigureAwait(false);
        if (receipt?.Installation is not { } installed)
            return new InstallationUninstallResult(false, 0, 0);

        var changes = new List<InstallationChange>();
        int preserved = 0;
        foreach (ManifestFile file in installed.Manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (ManagedInstallation.IsClientConfiguration(file.Path))
            {
                if (File.Exists(Path.Combine(state.Root, file.Path))) preserved++;
                continue;
            }

            var expected = InstallationFileIdentity.From(file);
            InstallationFileIdentity? local;
            try
            {
                string path = ManagedInstallationPath.ResolveFile(state.Root, file.Path);
                local = await ObserveFileAsync(path, token).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                // A former managed path may now hold a directory, link or oversized user file.
                preserved++;
                continue;
            }

            if (local == expected) changes.Add(new InstallationChange(file.Path, expected, null));
            else if (local is not null) preserved++;
        }

        var journal = new InstallationJournal(Guid.NewGuid(), Guid.Empty, receipt.TransactionId, state.Root,
            installed.Manifest.Release.ReleaseId, changes.AsReadOnly(), Removing: true);
        await RunJournalAsync(state, journal, () =>
        {
            WindowsInstallationProcess.RequireStopped(state.Root);
            token.ThrowIfCancellationRequested();
            return state.WriteRemovedAsync(journal.Id);
        }, token).ConfigureAwait(false);
        return new InstallationUninstallResult(true, changes.Count, preserved);
    }

    private async Task RunJournalAsync(InstallationTransactionState state, InstallationJournal journal, Func<Task> commit,
        CancellationToken token)
    {
        var changes = journal.Changes;
        InstallationStager.RequireFreeSpace(state.DirectoryPath, EstimateJournalBytes(changes));
        WindowsInstallationProcess.RequireStopped(state.Root);
        token.ThrowIfCancellationRequested();
        await state.WriteJournalAsync(journal).ConfigureAwait(false);
        try
        {
            observe?.Invoke(InstallationTransactionPhase.JournalWritten, 0);
            token.ThrowIfCancellationRequested();
            if (changes.Any(change => change.Original is not null))
                Directory.CreateDirectory(state.BackupDirectory(journal.Id));

            for (int index = 0; index < changes.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (string.Equals(changes[index].Path, DistributionProduct.ClientExecutable, StringComparison.OrdinalIgnoreCase))
                    WindowsInstallationProcess.RequireStopped(state.Root);
                await ApplyChangeAsync(state, journal, index, token).ConfigureAwait(false);
                observe?.Invoke(InstallationTransactionPhase.FileApplied, index + 1);
            }

            await commit().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            try { await RecoverLockedAsync(state, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception recovery) { throw new AggregateException("The installation operation failed and automatic recovery needs attention.", failure, recovery); }
            throw;
        }

        observe?.Invoke(InstallationTransactionPhase.Committed, changes.Count);
        TryCleanCommitted(state, journal);
    }

    private static async Task<List<InstallationChange>> PlanChangesAsync(InstallationTransactionState state, Guid stageId,
        StagedInstallation staged, InstalledInstallation? previous, CancellationToken token)
    {
        var target = staged.Plan.Release.Files.Manifest.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var owned = (previous?.Manifest.Files ?? []).ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var prepared = staged.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        if (prepared.Values.Any(file => !target.TryGetValue(file.Path, out var signed) || file != signed))
            throw new InvalidDataException("Staged files conflict with the verified target manifest.");

        var result = new List<InstallationChange>();
        foreach (ManifestFile file in prepared.Values)
        {
            token.ThrowIfCancellationRequested();
            var next = InstallationFileIdentity.From(file);
            string live = ManagedInstallationPath.ResolveFile(state.Root, file.Path);
            if (ManagedInstallation.IsClientConfiguration(file.Path))
            {
                using var configuration = ManagedInstallationPath.OpenForVerification(live);
                if (configuration != null) continue;
            }

            await RequireIdentityAsync(state.Staged(stageId, file.Path), next, token).ConfigureAwait(false);

            var current = await ObserveFileAsync(live, token).ConfigureAwait(false);
            if (current == next) continue;
            if (current is not null && (ManagedInstallation.IsClientConfiguration(file.Path) || !owned.ContainsKey(file.Path)))
                throw new InvalidDataException($"A local file whose ownership could not be established conflicts with the release path {file.Path}.");
            result.Add(new InstallationChange(file.Path, current, next));
        }

        foreach (ManifestFile old in owned.Values)
        {
            if (target.ContainsKey(old.Path) || ManagedInstallation.IsClientConfiguration(old.Path)) continue;
            token.ThrowIfCancellationRequested();
            var expected = InstallationFileIdentity.From(old);
            string path = ManagedInstallationPath.ResolveFile(state.Root, old.Path);
            if (await ObserveFileAsync(path, token).ConfigureAwait(false) == expected)
                result.Add(new InstallationChange(old.Path, expected, null));
        }
        return result;
    }

    private static async Task ApplyChangeAsync(InstallationTransactionState state, InstallationJournal journal, int index,
        CancellationToken token)
    {
        var change = journal.Changes[index];
        string live = ManagedInstallationPath.ResolveFile(state.Root, change.Path);
        string backup = state.Backup(journal.Id, index);
        await RequireIdentityAsync(live, change.Original, token).ConfigureAwait(false);
        if (change.Target is { } target)
        {
            string source = state.Staged(journal.StageId, change.Path);
            await RequireIdentityAsync(source, target, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            if (change.Original is null) File.Move(source, live);
            else File.Replace(source, live, backup);
        }
        else
        {
            token.ThrowIfCancellationRequested();
            File.Move(live, backup);
        }

        if (change.Original is not null)
            await RequireIdentityAsync(backup, change.Original, token).ConfigureAwait(false);
    }

    private static async Task<bool> RecoverLockedAsync(InstallationTransactionState state, CancellationToken token,
        bool requireCleanup = true)
    {
        var journal = await state.ReadJournalAsync(token).ConfigureAwait(false);
        if (journal is null) return false;
        var receipt = await state.ReadReceiptAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (receipt?.TransactionId == journal.Id)
        {
            if (journal.Removing ? receipt.Installation is not null : receipt.Installation?.Manifest.Release.ReleaseId != journal.ReleaseId)
                throw new InvalidDataException("The installation journal does not match the committed receipt.");
            TryCleanCommitted(state, journal);
            if (requireCleanup && await state.ReadJournalAsync(token).ConfigureAwait(false) is not null)
                throw new IOException("The committed installation journal could not be cleaned.");
            return true;
        }
        if (receipt?.TransactionId != journal.PreviousId)
            throw new InvalidDataException("The installation journal no longer matches the previous installed release.");

        WindowsInstallationProcess.RequireStopped(state.Root);
        for (int index = journal.Changes.Count - 1; index >= 0; index--)
        {
            if (string.Equals(journal.Changes[index].Path, DistributionProduct.ClientExecutable, StringComparison.OrdinalIgnoreCase))
                WindowsInstallationProcess.RequireStopped(state.Root);
            await RevertChangeAsync(state, journal, index).ConfigureAwait(false);
        }

        CleanRollback(state, journal);
        state.ClearJournal();
        TryCleanStage(state, journal.StageId);
        return true;
    }

    private static async Task RevertChangeAsync(InstallationTransactionState state, InstallationJournal journal, int index)
    {
        var change = journal.Changes[index];
        string live = ManagedInstallationPath.ResolveFile(state.Root, change.Path);
        var local = await ObserveFileAsync(live, CancellationToken.None).ConfigureAwait(false);
        if (change.Original is null)
        {
            string stage = state.Staged(journal.StageId, change.Path);
            var incoming = await ObserveFileAsync(stage, CancellationToken.None).ConfigureAwait(false);
            if (incoming == change.Target || local is null) return;
            if (incoming is not null || local != change.Target) throw RecoveryConflict(change.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(stage)!);
            File.Move(live, stage);
            return;
        }

        string backup = state.Backup(journal.Id, index);
        var saved = await ObserveFileAsync(backup, CancellationToken.None).ConfigureAwait(false);
        if (saved is not null && saved != change.Original) throw RecoveryConflict(change.Path);
        if (local == change.Original) return;
        if (saved is null || local is not null && local != change.Target) throw RecoveryConflict(change.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(live)!);
        if (local is null) File.Move(backup, live);
        else File.Replace(backup, live, null);
        await RequireIdentityAsync(live, change.Original, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<InstallationFileIdentity?> ObserveFileAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using FileStream? stream = ManagedInstallationPath.OpenForVerification(path);
        if (stream is null) return null;
        long length = stream.Length;
        if (length > ManifestLimits.Default.MaxFileBytes)
            throw new InvalidDataException("A local file exceeds the managed file size limit.");
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        return new InstallationFileIdentity(length, hash);
    }

    private static async Task RequireIdentityAsync(string path, InstallationFileIdentity? expected, CancellationToken token)
    {
        if (await ObserveFileAsync(path, token).ConfigureAwait(false) != expected)
            throw new InvalidDataException("An installation file no longer matches its expected size and SHA-256.");
    }

    private InstallationTransactionState OpenState(string gameRoot)
    {
        string root = ManagedInstallationPath.ValidateRoot(gameRoot);
        string privateRoot = ManagedInstallationPath.ValidateRoot(workspace);
        if (IsInside(root, privateRoot) || IsInside(privateRoot, root) ||
            !string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(privateRoot), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Applying a release requires a separate private directory on the installation volume.");
        return new InstallationTransactionState(privateRoot, root);
    }

    private static Guid ValidateStage(InstallationTransactionState state, StagedInstallation staged)
    {
        string operation = ManagedInstallationPath.ValidateRoot(staged.OperationDirectory);
        if (!Guid.TryParseExact(Path.GetFileName(operation), "N", out Guid id) || id == Guid.Empty ||
            !string.Equals(state.Operation(id), operation, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.Combine(operation, "files"), staged.FilesDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Installation staging is outside the private operation directory.");
        return id;
    }

    private static void ValidateVersion(InstalledInstallation? previous, PublicationCheckpoint next)
    {
        if (previous is null) return;
        var installed = previous.Publication;
        if (next.Epoch < installed.Epoch || next.Epoch == installed.Epoch && (next.Generation < installed.Generation ||
            next.Generation == installed.Generation && next != installed))
            throw new InvalidDataException("The release predates the installed publication.");
    }

    private static void CleanRollback(InstallationTransactionState state, InstallationJournal journal)
    {
        string directory = state.BackupDirectory(journal.Id);
        if (!Directory.Exists(directory)) return;
        for (int index = 0; index < journal.Changes.Count; index++)
            if (journal.Changes[index].Original is not null)
                File.Delete(state.Backup(journal.Id, index));
        Directory.Delete(directory);
    }

    private static void TryCleanCommitted(InstallationTransactionState state, InstallationJournal journal)
    {
        try
        {
            CleanRollback(state, journal);
            state.ClearJournal();
            TryCleanStage(state, journal.StageId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The installed receipt is the commit point. A later recovery retries cleanup only.
        }
    }

    private static void TryCleanStage(InstallationTransactionState state, Guid stage)
    {
        try { CleanStage(state, stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private static void CleanStage(InstallationTransactionState state, Guid stage)
    {
        if (stage == Guid.Empty) return;
        string directory = state.Operation(stage);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static long EstimateJournalBytes(IReadOnlyCollection<InstallationChange> changes) => FileManifest.MaxWireBytes * 2L + changes.Count * 1600L;

    private static bool IsInside(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static InvalidDataException RecoveryConflict(string path) =>
        new($"The installation changed during recovery. The private backup for {path} was preserved.");

    private sealed class UnmanagedLaunchPermit : IDisposable
    {
        internal static readonly UnmanagedLaunchPermit Instance = new();
        public void Dispose() { }
    }
}
