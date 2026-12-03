using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Utility;
using TheSandbox.Plugin.Installation;

namespace TheSandbox.Plugin;

[GeneratedComClass]
internal sealed partial class LocalGameManager(Lazy<DistributionInstallation?> distribution) : GameManagerBase, ITheSandboxGameInstallation
{
    internal const string ExecutableName = "Game.exe";

    protected override HttpClient ApiResponseHttpClient { get; set; } = new();
    protected override bool HasPreload => false;
    private volatile GameInstallationStatus? status;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private string? statusDirectory;
    private long nextRefresh;
    private readonly object launchGate = new();
    private Guid launchId;
    private IDisposable? launchLease;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> requests = new();

    protected override bool HasUpdate => status?.State is GameInstallationState.UpdateAvailable or GameInstallationState.RepairRequired;
    protected override bool IsInstalled => IsTheSandboxInstallation(CurrentGameInstallPath);

    protected override Task<int> InitAsync(CancellationToken token) =>
        token.IsCancellationRequested ? Task.FromCanceled<int>(token) : Task.FromResult(0);

    public override void LoadConfig() { }
    public override void SaveConfig() { }

    // Collapse persists the chosen directory in its game profile.
    protected override string? CurrentGameInstallPath
    {
        get => ValidateGameDirectory(field);
        set
        {
            string? path = ValidateGameDirectory(value);
            if (!string.Equals(path, field, StringComparison.OrdinalIgnoreCase))
            {
                CurrentGameVersion = GameVersion.Empty;
                InvalidateDistributionStatus();
            }

            field = path;
        }
    }

    protected override void SetGamePathInner(string gamePath) { }
    protected override void SetCurrentGameVersionInner(in GameVersion gameVersion) { }

    protected override Task<string?> FindExistingInstallPathAsyncInner(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsInstalled)
            return Task.FromResult(CurrentGameInstallPath);

        // Only look beside the launcher. The folder picker handles installs in other locations.
        string? loaderDirectory = ValidateGameDirectory(SharedStaticV1Ext.CurrentLoaderDirectory);
        return Task.FromResult(IsTheSandboxInstallation(loaderDirectory) ? loaderDirectory : null);
    }

    public void IsDistributionConfigured(out int configured) => configured = distribution.Value != null ? 1 : 0;

    public void RefreshInstallationAsync(in Guid cancellation, out nint result) =>
        result = RunRequestAsync(cancellation, async token =>
        {
            await RefreshAsync(token).ConfigureAwait(false);
            return 0;
        }).AsResult();

    public void VerifyInstallationAsync(in Guid cancellation, out nint result) =>
        result = RunRequestAsync(cancellation, VerifyAsync).AsResult();

    public void PrepareLaunchAsync(string directory, in Guid leaseId, in Guid cancellation, out nint result)
    {
        Guid lease = leaseId;
        result = RunRequestAsync(cancellation, async token =>
        {
            await PrepareAsync(directory, lease, token).ConfigureAwait(false);
            return 0;
        }).AsResult();
    }

    public void CancelInstallationRequest(in Guid request)
    {
        if (!requests.TryGetValue(request, out var source)) return;
        try { source.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task<T> RunRequestAsync<T>(Guid id, Func<CancellationToken, Task<T>> run)
    {
        using var source = new CancellationTokenSource();
        if (id == Guid.Empty || !requests.TryAdd(id, source))
            throw new InvalidOperationException("The installation request identifier is invalid or already in use.");
        try { return await run(source.Token).ConfigureAwait(false); }
        finally { requests.TryRemove(id, out _); }
    }

    public void ReleaseLaunch(in Guid leaseId)
    {
        lock (launchGate)
        {
            if (launchId != leaseId) return;
            launchLease?.Dispose();
            launchLease = null;
            launchId = Guid.Empty;
        }
    }

    private async Task PrepareAsync(string directory, Guid leaseId, CancellationToken token)
    {
        string? selected = CurrentGameInstallPath;
        if (leaseId == Guid.Empty || selected is null ||
            !string.Equals(selected, ValidateGameDirectory(directory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected game installation changed.");
        if (distribution.Value == null) return;

        var transaction = new InstallationTransaction(DistributionInstallation.GetWorkspace(selected));
        IDisposable permit = await transaction.AcquireLaunchPermitAsync(selected, token).ConfigureAwait(false);
        lock (launchGate)
        {
            if (IsDisposed || launchLease != null || token.IsCancellationRequested ||
                !string.Equals(selected, CurrentGameInstallPath, StringComparison.OrdinalIgnoreCase))
            {
                permit.Dispose();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The selected game installation is unavailable.");
            }
            launchId = leaseId;
            launchLease = permit;
        }
    }

    private async Task<int> VerifyAsync(CancellationToken token)
    {
        string directory = CurrentGameInstallPath ?? throw new InvalidOperationException("Select the game directory.");
        var source = DistributionAvailability.Require(distribution, token);
        var verification = await source.VerifyAsync(directory, token).ConfigureAwait(false);
        return verification.Files.Count(file => file.State != ManagedFileState.Verified);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        string? directory = CurrentGameInstallPath;
        if (directory is null || distribution.Value is not { } source)
            return;
        await RefreshAsync(source, directory, token).ConfigureAwait(false);
    }

    private async Task RefreshAsync(DistributionInstallation source, string directory, CancellationToken token)
    {
        await refreshGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (string.Equals(statusDirectory, directory, StringComparison.OrdinalIgnoreCase) && Environment.TickCount64 < Interlocked.Read(ref nextRefresh))
                return;
            var current = await source.GetStatusAsync(directory, IsTheSandboxInstallation(directory), token).ConfigureAwait(false);
            if (!string.Equals(CurrentGameInstallPath, directory, StringComparison.OrdinalIgnoreCase))
                return;
            status = current;
            statusDirectory = directory;
            Interlocked.Exchange(ref nextRefresh, Environment.TickCount64 + 30_000);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            if (string.Equals(CurrentGameInstallPath, directory, StringComparison.OrdinalIgnoreCase))
            {
                status = new(GameInstallationState.Failed);
                statusDirectory = directory;
                Interlocked.Exchange(ref nextRefresh, Environment.TickCount64 + 10_000);
            }
        }
        finally { refreshGate.Release(); }
    }

    internal void InvalidateDistributionStatus()
    {
        status = null;
        Interlocked.Exchange(ref nextRefresh, 0);
    }

    public override void Dispose()
    {
        lock (launchGate)
        {
            launchLease?.Dispose();
            launchLease = null;
            launchId = Guid.Empty;
        }
        foreach (Guid request in requests.Keys) CancelInstallationRequest(in request);
        base.Dispose();
    }

    // Public media is fetched by the news cache. The game manager only handles local installations.
    public override void DownloadAssetAsync(LauncherPathEntry entry, FileHandle outputStreamHandle,
        PluginFiles.FileReadProgressDelegate? progress, in Guid cancelToken, out nint result) =>
        result = RejectDownload();

    public override void DownloadAssetAsync(string url, FileHandle outputStreamHandle,
        PluginFiles.FileReadProgressDelegate? progress, in Guid cancelToken, out nint result) =>
        result = RejectDownload();

    private static nint RejectDownload() =>
        Task.FromException(new NotSupportedException("The local game manager does not download assets.")).AsResult();

    private static string? ValidateGameDirectory(string? directory)
    {
        // Require an ordinary drive path before touching the filesystem. UNC, device paths,
        // relative paths and alternate data streams must never be passed to file APIs.
        if (directory is not { Length: >= 3 } ||
            !char.IsAsciiLetter(directory[0]) || directory[1] != ':' || directory[2] is not ('/' or '\\') ||
            directory.AsSpan(2).Contains(':'))
            return null;

        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string root = Path.GetPathRoot(fullPath)!;
            if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram) ||
                !IsSafePathEntry(root, isDirectory: true, allowMissing: false))
                return null;

            string current = root;
            foreach (string part in fullPath[root.Length..].Split(Path.DirectorySeparatorChar))
            {
                if (part.Length == 0)
                    continue;

                current = Path.Combine(current, part);
                if (!IsSafePathEntry(current, isDirectory: true))
                    return null;
            }

            // An empty directory can be selected for installation. Existing content must
            // match the expected types before the path is ever offered to the launcher.
            string playerData = Path.Combine(fullPath, "Game_Data");
            return IsSafePathEntry(Path.Combine(fullPath, ExecutableName), isDirectory: false) &&
                   IsSafePathEntry(playerData, isDirectory: true) &&
                   IsSafePathEntry(Path.Combine(playerData, "app.info"), isDirectory: false)
                ? fullPath
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsSafePathEntry(string path, bool isDirectory, bool allowMissing = true)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) == 0 &&
                   ((attributes & FileAttributes.Directory) != 0) == isDirectory;
        }
        catch (IOException ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
    }

    private static bool IsTheSandboxInstallation(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !File.Exists(Path.Combine(directory, ExecutableName)))
            return false;

        // Game.exe is a generic Unity filename. app.info distinguishes our client from other games.
        string appInfo = Path.Combine(directory, "Game_Data", "app.info");
        try
        {
            var info = new FileInfo(appInfo);
            if (!info.Exists || info.Length is 0 or > 4096)
                return false;

            using var reader = File.OpenText(appInfo);
            reader.ReadLine(); // Unity company name
            return reader.ReadLine() == TheSandboxPresetConfig.Title;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
