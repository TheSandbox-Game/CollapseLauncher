using TheSandbox.Distribution.Contracts;
using TheSandbox.Plugin.Distribution;

namespace TheSandbox.Plugin.Installation;

internal enum InstallationAction { UseLocal, DownloadFull, UsePatch, PreserveConfiguration }

internal sealed record PlannedInstallationFile(ManifestFile File, InstallationAction Action,
    string? SourcePath = null, ManifestPatch? Patch = null)
{
    internal bool KeepInPlace => Action == InstallationAction.PreserveConfiguration ||
        Action == InstallationAction.UseLocal && File.Path == SourcePath;
}

internal sealed record InstallationPlan(string RootPath, VerifiedDistributionRelease Release,
    IReadOnlyList<PlannedInstallationFile> Files, IReadOnlyList<ManagedFileVerification> ObsoleteManagedFiles,
    long DownloadBytes, long StagedFileBytes);

internal interface IInstallationPatchApplier
{
    bool Supports(ManifestPatch patch);

    // Both inputs are immutable private files verified by the stager. The output path is new and private.
    // Return false for unsupported/corrupt patch data or a decoder failure. Propagate disk, path and cancellation errors.
    Task<bool> TryApplyAsync(ManifestPatch patch, string source, string patchObject, string output, CancellationToken token);
}

internal static class InstallationPlanner
{
    internal static InstallationPlan Create(VerifiedDistributionRelease release, InstallationVerification target,
        InstallationVerification? previousManaged = null, IInstallationPatchApplier? applier = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(target);
        var files = release.Files.Manifest;
        var paths = target.Files.ToDictionary(entry => entry.File.Path, StringComparer.OrdinalIgnoreCase);
        if (paths.Count != files.Files.Count || files.Files.Any(file => !paths.TryGetValue(file.Path, out var check) ||
            check.File != file))
            throw new InvalidDataException("The installation scan does not match the target manifest.");
        if (previousManaged is not null &&
            !string.Equals(target.RootPath, previousManaged.RootPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installation scans use different roots.");

        var earlier = (previousManaged?.Files ?? []).ToDictionary(entry => entry.File.Path, StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<(string Hash, long Size), string>();
        foreach (var check in earlier.Values.Concat(target.Files))
            if (check.State != ManagedFileState.Missing && check.LocalSize is { } size &&
                check.LocalSha256 is { } hash && ContentHash.IsValid(hash))
                sources.TryAdd((hash, size), check.File.Path);

        var patches = FindApplicablePatches(release.Patches, sources, applier);
        var actions = new List<PlannedInstallationFile>(files.Files.Count);
        var downloads = new HashSet<(InstallationAction Action, string Hash)>();
        long downloadBytes = 0;
        long stagedBytes = 0;
        foreach (ManifestFile file in files.Files)
        {
            PlannedInstallationFile action = PlanFile(file, paths[file.Path], earlier, sources, patches);
            actions.Add(action);
            if (!action.KeepInPlace)
                stagedBytes = checked(stagedBytes + file.Size);
            if (action.Action is (InstallationAction.DownloadFull or InstallationAction.UsePatch) &&
                downloads.Add((action.Action, action.Patch?.PatchHash ?? file.Sha256)))
                downloadBytes = checked(downloadBytes + (action.Patch?.PatchSize ?? file.Size));
        }

        var obsolete = earlier.Values.Where(entry => !paths.ContainsKey(entry.File.Path) &&
            !ManagedInstallation.IsClientConfiguration(entry.File.Path)).ToArray();
        return new InstallationPlan(target.RootPath, release, actions.AsReadOnly(), Array.AsReadOnly(obsolete),
            downloadBytes, stagedBytes);
    }

    private static PlannedInstallationFile PlanFile(ManifestFile file, ManagedFileVerification check,
        Dictionary<string, ManagedFileVerification> earlier, Dictionary<(string Hash, long Size), string> sources,
        Dictionary<string, (ManifestPatch Patch, string Source)> patches)
    {
        if (check.State == ManagedFileState.PreservedConfiguration && ManagedInstallation.IsClientConfiguration(file.Path))
            return new PlannedInstallationFile(file, InstallationAction.PreserveConfiguration);
        if (check.State == ManagedFileState.Verified && check.LocalSize == file.Size && check.LocalSha256 == file.Sha256)
        {
            string original = earlier.TryGetValue(file.Path, out var previous) && previous.LocalSha256 == file.Sha256
                ? previous.File.Path : file.Path;
            return new PlannedInstallationFile(file, InstallationAction.UseLocal, original);
        }
        if (sources.TryGetValue((file.Sha256, file.Size), out var existing))
            return new PlannedInstallationFile(file, InstallationAction.UseLocal, existing);

        if (patches.TryGetValue(file.Sha256, out var selected))
            return new PlannedInstallationFile(file, InstallationAction.UsePatch, selected.Source, selected.Patch);
        return new PlannedInstallationFile(file, InstallationAction.DownloadFull);
    }

    private static Dictionary<string, (ManifestPatch Patch, string Source)> FindApplicablePatches(PatchManifest manifest,
        Dictionary<(string Hash, long Size), string> sources, IInstallationPatchApplier? applier)
    {
        var selected = new Dictionary<string, (ManifestPatch Patch, string Source)>(StringComparer.Ordinal);
        if (applier is null)
            return selected;

        foreach (ManifestPatch patch in manifest.Patches)
        {
            // A 10% transfer saving leaves room for the additional disk reads and patch application work.
            if (patch.PatchSize > patch.TargetSize - (patch.TargetSize + 9) / 10 || !applier.Supports(patch) ||
                !sources.TryGetValue((patch.SourceHash, patch.SourceSize), out var source))
                continue;

            if (!selected.TryGetValue(patch.TargetHash, out var current) || patch.PatchSize < current.Patch.PatchSize ||
                (patch.PatchSize == current.Patch.PatchSize && string.CompareOrdinal(patch.PatchHash, current.Patch.PatchHash) < 0))
                selected[patch.TargetHash] = (patch, source);
        }

        return selected;
    }
}
