using TheSandbox.Distribution.Contracts;
using TheSandbox.Plugin.Distribution;

namespace TheSandbox.Plugin.Installation;

internal sealed class InstallationStagingStorage(string root, DistributionHttpTransport transport)
{
    private const int IoBufferBytes = 128 * 1024;

    internal string Resolve(string relativePath) => ManagedInstallationPath.ResolveFile(root, relativePath);

    internal static string FullObjectPath(string hash) => "objects/files/" + hash + ".blob";

    internal async Task<string> EnsureObjectAsync(DistributionObjectKind kind, string hash, long size,
        long followingOutputSize, Action<long> transferred, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ContentHash.IsValid(hash) || size < 0)
            throw new InvalidDataException("Invalid object identity in the installation plan.");

        string prefix = kind == DistributionObjectKind.File ? "objects/files/" : "objects/patches/";
        string blobRelative = kind == DistributionObjectKind.File ? FullObjectPath(hash) : prefix + hash + ".blob";
        string blob = Resolve(blobRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        InstallationWorkspaceSecurity.RequireFileIfPresent(blob);
        if (await InstallationStager.IsVerifiedAsync(blob, size, hash, token).ConfigureAwait(false))
            return blobRelative;

        File.Delete(blob);
        string partial = Resolve(prefix + hash + ".part");
        InstallationWorkspaceSecurity.RequireFileIfPresent(partial);
        long previous = 0;
        using (FileStream? existing = ManagedInstallationPath.OpenForVerification(partial))
            if (existing is not null)
                previous = existing.Length;

        InstallationStager.RequireFreeSpace(partial, checked(Math.Max(0, size - previous) + followingOutputSize));
        using (var stream = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                   IoBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await transport.DownloadObjectAsync(kind, hash, size, stream, token, new InlineProgress(transferred))
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            stream.Flush(flushToDisk: true);
        }

        token.ThrowIfCancellationRequested();
        File.Move(partial, blob);
        return blobRelative;
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
