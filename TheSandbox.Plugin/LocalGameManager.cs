using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using Hi3Helper.Plugin.Core;
using Hi3Helper.Plugin.Core.Management;
using Hi3Helper.Plugin.Core.Management.Api;
using Hi3Helper.Plugin.Core.Utility;

namespace TheSandbox.Plugin;

[GeneratedComClass]
internal sealed partial class LocalGameManager : GameManagerBase
{
    internal const string ExecutableName = "Game.exe";

    protected override HttpClient ApiResponseHttpClient { get; set; } = new();
    protected override bool HasPreload => false;
    protected override bool HasUpdate => false;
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
                CurrentGameVersion = GameVersion.Empty;

            field = path;
        }
    }

    protected override void SetGamePathInner(string gamePath) { }
    protected override void SetCurrentGameVersionInner(in GameVersion gameVersion) { }

    protected override Task<string?> FindExistingInstallPathAsyncInner(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled<string?>(token);

        if (IsInstalled)
            return Task.FromResult(CurrentGameInstallPath);

        // Only look beside the launcher. The folder picker handles installs in other locations.
        string? loaderDirectory = ValidateGameDirectory(SharedStaticV1Ext.CurrentLoaderDirectory);
        return Task.FromResult(IsTheSandboxInstallation(loaderDirectory) ? loaderDirectory : null);
    }

    // The local game manager never takes ownership of a download stream. Asset transfers
    // belong to TheSandboxLauncherApi, which uses the Distribution client.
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
