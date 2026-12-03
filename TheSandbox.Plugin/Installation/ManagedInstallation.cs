using System.Security.Cryptography;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;

namespace TheSandbox.Plugin.Installation;

internal enum ManagedFileState { Verified, Missing, Changed, PreservedConfiguration }

internal readonly record struct ManagedFileVerification(ManifestFile File, ManagedFileState State, long? LocalSize = null,
    string? LocalSha256 = null)
{
    internal bool RequiresRepair => State is ManagedFileState.Missing or ManagedFileState.Changed;
}

internal readonly record struct ManagedVerificationProgress(int CompletedFiles, int TotalFiles, string RelativePath);

internal sealed record InstallationVerification(string RootPath, IReadOnlyList<ManagedFileVerification> Files)
{
    internal bool IsComplete => Files.All(check => !check.RequiresRepair);
    internal bool HasMatchingFiles => Files.Any(check => check.State == ManagedFileState.Verified);
}

internal static class ManagedInstallation
{
    // The distributed client includes a starter auth.json. Once present it belongs to the player.
    internal static bool IsClientConfiguration(string path) =>
        string.Equals(path, "auth.json", StringComparison.OrdinalIgnoreCase);
    internal static Task<InstallationVerification> VerifyAsync(string directory, VerifiedFileManifest files, CancellationToken token,
        IProgress<ManagedVerificationProgress>? progress = null, bool hashChangedSizeFiles = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        return VerifyManifestAsync(directory, files.Manifest, token, progress, hashChangedSizeFiles);
    }

    internal static async Task<InstallationVerification> VerifyManifestAsync(string directory, FileManifest manifest,
        CancellationToken token, IProgress<ManagedVerificationProgress>? progress = null, bool hashChangedSizeFiles = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        token.ThrowIfCancellationRequested();
        manifest.Validate();
        string root = ManagedInstallationPath.ValidateRoot(directory);
        var checks = new ManagedFileVerification[manifest.Files.Count];

        for (int index = 0; index < checks.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            ManifestFile file = manifest.Files[index];
            string path = ManagedInstallationPath.ResolveFileUnderValidatedRoot(root, file.Path);
            checks[index] = await VerifyFileAsync(path, file, hashChangedSizeFiles, token).ConfigureAwait(false);
            progress?.Report(new ManagedVerificationProgress(index + 1, checks.Length, file.Path));
        }

        token.ThrowIfCancellationRequested();
        return new InstallationVerification(root, Array.AsReadOnly(checks));
    }

    private static async Task<ManagedFileVerification> VerifyFileAsync(string path, ManifestFile file, bool hashChangedSizeFiles,
        CancellationToken token)
    {
        using FileStream? stream = ManagedInstallationPath.OpenForVerification(path);
        if (stream is null) return new ManagedFileVerification(file, ManagedFileState.Missing);
        if (IsClientConfiguration(file.Path)) return new ManagedFileVerification(file, ManagedFileState.PreservedConfiguration);

        long length = stream.Length;
        if (length != file.Size && (!hashChangedSizeFiles || length > ManifestLimits.Default.MaxFileBytes))
            return new ManagedFileVerification(file, ManagedFileState.Changed, length);

        string localHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        var state = length == file.Size && localHash == file.Sha256 ? ManagedFileState.Verified : ManagedFileState.Changed;
        return new ManagedFileVerification(file, state, length, localHash);
    }
}
