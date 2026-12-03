using TheSandbox.Plugin.Installation;

namespace TheSandbox.Plugin.News;

internal sealed class LauncherNewsMediaCache(string directory)
{
    private const int KeepFiles = 12;

    internal async Task<Uri?> GetOrDownloadAsync(LauncherNewsClient client, NewsMedia media, CancellationToken token)
    {
        string destination = ManagedInstallationPath.ResolveFile(directory, media.Name);
        if (await HasMediaAsync(destination, media, token).ConfigureAwait(false)) return new Uri(destination);

        byte[] content = await client.GetMediaAsync(media, token).ConfigureAwait(false);
        Directory.CreateDirectory(ManagedInstallationPath.ValidateRoot(directory));
        string staging = ManagedInstallationPath.ResolveFile(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024,
                FileOptions.Asynchronous))
                await stream.WriteAsync(content, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            destination = ManagedInstallationPath.ResolveFile(directory, media.Name);
            File.Move(staging, destination, overwrite: true);
            return await HasMediaAsync(destination, media, token).ConfigureAwait(false) ? new Uri(destination) : null;
        }
        finally
        {
            string path = ManagedInstallationPath.ResolveFile(directory, Path.GetFileName(staging));
            File.Delete(path);
        }
    }

    internal void Trim(IReadOnlyCollection<string> retained)
    {
        string root = ManagedInstallationPath.ValidateRoot(directory);
        if (!Directory.Exists(root)) return;
        var files = new List<FileInfo>();
        foreach (var file in new DirectoryInfo(root).EnumerateFiles().Take(32))
        {
            if (LauncherNewsClient.TryParseMediaPath(LauncherNewsClient.MediaRoute + file.Name) != null
                && (file.Attributes & FileAttributes.ReparsePoint) == 0 && !retained.Contains(file.Name, StringComparer.Ordinal))
                files.Add(file);
        }

        foreach (var file in files.OrderByDescending(file => file.LastWriteTimeUtc).Skip(Math.Max(0, KeepFiles - retained.Count)))
            File.Delete(ManagedInstallationPath.ResolveFile(directory, file.Name));
    }

    private static async Task<bool> HasMediaAsync(string path, NewsMedia media, CancellationToken token)
    {
        using FileStream? stream = ManagedInstallationPath.OpenForVerification(path);
        if (stream == null || stream.Length is <= 0 or > LauncherNewsClient.MaximumMediaBytes) return false;
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return LauncherNewsClient.IsExpectedMedia(bytes, media);
    }
}
