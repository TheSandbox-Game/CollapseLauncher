using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.NuGet;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal sealed class TheSandboxLauncherUpdate : IDisposable
{
    private readonly TheSandboxLauncherUpdateSource _source;
    private readonly IVelopackLocator _locator;
    private readonly ProductUpdateManager _manager;

    private TheSandboxLauncherUpdate(TheSandboxLauncherUpdateSource source, IVelopackLocator locator)
    {
        _source = source;
        _locator = locator;
        _manager = new ProductUpdateManager(locator);
    }

    internal static TheSandboxLauncherUpdate? TryOpen(IVelopackLogger logger)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var settings = TheSandboxLauncherUpdateSettings.ReadEmbedded(Assembly.GetExecutingAssembly());
        if (settings == null) return null;
        var locator = new WindowsVelopackLocator(new DefaultProcessImpl(logger), logger);
        if (locator.AppId != TheSandboxLauncherUpdateManifest.PackageId || locator.Channel != TheSandboxLauncherUpdateManifest.Channel
            || locator.CurrentlyInstalledVersion == null) return null;
        RequireLayout(locator);
        return new TheSandboxLauncherUpdate(new TheSandboxLauncherUpdateSource(settings), locator);
    }

    internal async Task<TheSandboxLauncherUpdateManifest?> CheckAsync(CancellationToken token)
    {
        var release = await _source.CheckAsync(DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        return release != null && IsNewer(release) ? release : null;
    }

    internal async Task ApplyAsync(TheSandboxLauncherUpdateManifest release, Action<int> report, CancellationToken token,
        params string?[] protectedDirectories)
    {
        RequireUsableRelease(release);
        RequireProtectedDirectories(_locator, protectedDirectories);
        using var updateLock = await _manager.AcquirePackageLockAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string destination = GetPackagePath(_locator, release);
        if (!await IsPreparedAsync(destination, release, token).ConfigureAwait(false))
        {
            string staging = Path.Combine(_locator.PackagesDir!, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await _source.DownloadAsync(release, stream, report, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                destination = GetPackagePath(_locator, release);
                File.Move(staging, destination, overwrite: true);
            }
            finally
            {
                RequirePath(staging, directory: false, required: false);
                File.Delete(staging);
            }
        }

        // Hold the read handle through the handoff so another process cannot write or replace the package before Update.exe starts.
        using var package = OpenPackage(GetPackagePath(_locator, release));
        var asset = await VerifyAssetAsync(package, release, token).ConfigureAwait(false);
        RequireUsableRelease(release);
        RequireProtectedDirectories(_locator, protectedDirectories);
        token.ThrowIfCancellationRequested();
        report(100);
        _manager.ApplyUpdatesAndRestart(asset);
    }

    internal static async Task<VelopackAsset> VerifyAssetAsync(FileStream package, TheSandboxLauncherUpdateManifest release,
        CancellationToken token)
    {
        await TheSandboxLauncherUpdateSource.VerifyPackageAsync(package, release, token).ConfigureAwait(false);
        var zip = new ZipPackage(package.Name);
        var asset = VelopackAsset.FromZipPackageNoChecksum(zip);
        if (asset.PackageId != TheSandboxLauncherUpdateManifest.PackageId || zip.Channel != TheSandboxLauncherUpdateManifest.Channel
            || asset.Type != VelopackAssetType.Full || asset.FileName != release.FileName
            || asset.Version?.ToString() != release.Version.ToString(3))
            throw new InvalidDataException("The signed archive has a different Velopack package identity.");
        return asset with { SHA256 = release.Sha256 };
    }

    private static FileStream OpenPackage(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> IsPreparedAsync(string path, TheSandboxLauncherUpdateManifest release, CancellationToken token)
    {
        try
        {
            using var stream = OpenPackage(path);
            await TheSandboxLauncherUpdateSource.VerifyPackageAsync(stream, release, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or InvalidDataException) { return false; }
    }

    private bool IsNewer(TheSandboxLauncherUpdateManifest release) =>
        SemanticVersion.Parse(release.Version.ToString(3)) > _manager.CurrentVersion;

    private void RequireUsableRelease(TheSandboxLauncherUpdateManifest release)
    {
        release.RequireFresh(DateTimeOffset.UtcNow);
        if (!IsNewer(release)) throw new InvalidDataException("The launcher will only install a newer version.");
        RequireLayout(_locator);
    }

    internal static string GetPackagePath(IVelopackLocator locator, TheSandboxLauncherUpdateManifest release)
    {
        RequireLayout(locator);
        if (release.FileName != TheSandboxLauncherUpdateManifest.GetPackageName(release.Version.ToString(3)))
            throw new InvalidDataException("The signed package filename is not canonical.");
        return RequirePath(Path.Combine(locator.PackagesDir!, release.FileName), directory: false, required: false);
    }

    internal static void RequireProtectedDirectories(IVelopackLocator locator, params string?[] protectedDirectories)
    {
        string current = locator.AppContentDir!;
        string packages = locator.PackagesDir!;
        foreach (string? path in protectedDirectories)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Overlaps(current, full) || Overlaps(packages, full))
                throw new InvalidDataException("Move the game or its data outside the launcher update directories.");
        }
        if (File.Exists(Path.Combine(current, "Game.exe")) || Directory.Exists(Path.Combine(current, "Game_Data")))
            throw new InvalidDataException("The launcher package contains an unpackaged game installation.");
    }

    private static bool Overlaps(string first, string second) => SamePath(first, second)
        || first.StartsWith(Path.EndsInDirectorySeparator(second) ? second : second + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(Path.EndsInDirectorySeparator(first) ? first : first + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static void RequireLayout(IVelopackLocator locator)
    {
        if (string.IsNullOrEmpty(locator.RootAppDir) || string.IsNullOrEmpty(locator.UpdateExePath)
            || string.IsNullOrEmpty(locator.PackagesDir) || string.IsNullOrEmpty(locator.AppContentDir)
            || locator.AppId != TheSandboxLauncherUpdateManifest.PackageId || locator.Channel != TheSandboxLauncherUpdateManifest.Channel)
            throw new InvalidDataException("The current application is not the TheSandbox Velopack installation.");

        string root = RequirePath(locator.RootAppDir, directory: true, required: true);
        string updater = RequirePath(locator.UpdateExePath, directory: false, required: true);
        string packages = RequirePath(locator.PackagesDir, directory: true, required: true);
        string current = RequirePath(locator.AppContentDir, directory: true, required: true);
        if (!SamePath(updater, Path.Combine(root, "Update.exe")) || !SamePath(packages, Path.Combine(root, "packages"))
            || !SamePath(current, Path.Combine(root, "current")))
            throw new InvalidDataException("The TheSandbox Velopack directory layout is invalid.");
        RequirePath(Path.Combine(packages, ".velopack_lock"), directory: false, required: false);
    }

    private static bool SamePath(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static string RequirePath(string path, bool directory, bool required)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')
            || path.AsSpan(2).Contains(':')) throw new InvalidDataException("An ordinary Windows launcher path is required.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string root = Path.GetPathRoot(full)!;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("The launcher update requires a local disk.");
        string current = root;
        foreach (string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0
                    || attributes.HasFlag(FileAttributes.Directory) != (directory || !SamePath(current, full)))
                    throw new InvalidDataException("The launcher update path uses an unsafe file type or redirect.");
            }
            catch (FileNotFoundException) when (!required && SamePath(current, full)) { }
        }
        return full;
    }

    public void Dispose() => _source.Dispose();

    private sealed class ProductUpdateManager(IVelopackLocator locator) : UpdateManager(new UpdateOptions
    {
        ExplicitChannel = TheSandboxLauncherUpdateManifest.Channel,
        AllowVersionDowngrade = false
    }, locator)
    {
        internal Task<IDisposable> AcquirePackageLockAsync() => AcquireUpdateLock();
    }
}
