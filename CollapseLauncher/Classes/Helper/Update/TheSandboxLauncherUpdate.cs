using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using static CollapseLauncher.Helper.Update.TheSandboxLauncherUpdateFiles;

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

    internal bool CanApply => TheSandboxLauncherUpdateWorkerClient.IsAvailable(_locator.AppContentDir!);

    internal async Task<TheSandboxLauncherUpdateOffer?> CheckAsync(CancellationToken token)
    {
        var release = await _source.CheckAsync(DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        return release != null && IsNewer(release.Manifest) ? release : null;
    }

    internal async Task ApplyAsync(TheSandboxLauncherUpdateOffer offer, Action<int> report, CancellationToken token,
        params string?[] protectedDirectories)
    {
        if (!CanApply) throw new InvalidDataException("The launcher update worker is unavailable.");
        var release = offer.Manifest;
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

        using var package = OpenStableRead(GetPackagePath(_locator, release));
        await VerifyAssetAsync(package, release, token).ConfigureAwait(false);
        RequireUsableRelease(release);
        RequireProtectedDirectories(_locator, protectedDirectories);
        token.ThrowIfCancellationRequested();
        report(100);
        // The worker has opened the same package and confirmed its digest before the launcher's handle is released.
        await TheSandboxLauncherUpdateWorkerClient.HandoffAsync(_locator.RootAppDir!, _locator.AppContentDir!, offer, token)
            .ConfigureAwait(false);
        Environment.Exit(0);
    }

    private static async Task<bool> IsPreparedAsync(string path, TheSandboxLauncherUpdateManifest release, CancellationToken token)
    {
        try
        {
            using var stream = OpenStableRead(path);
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
        string root = locator.RootAppDir!;
        foreach (string? path in protectedDirectories)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Overlaps(root, full))
                throw new InvalidDataException("Move the game or its data outside the launcher update directories.");
        }
        if (File.Exists(Path.Combine(current, "Game.exe")) || Directory.Exists(Path.Combine(current, "Game_Data")))
            throw new InvalidDataException("The launcher package contains an unpackaged game installation.");
    }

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
