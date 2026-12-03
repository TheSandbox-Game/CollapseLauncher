using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Velopack;
using Velopack.NuGet;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal static class TheSandboxLauncherUpdateFiles
{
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

    internal static FileStream OpenStableRead(string path)
    {
        path = RequirePath(path, directory: false, required: true);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            RequireOpenedPath(stream.SafeFileHandle, path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static IDisposable PinDirectoryChain(string directory)
    {
        string path = RequirePath(directory, directory: true, required: true);
        string volume = Path.GetPathRoot(path)!;
        var handles = new DirectoryChain();
        try
        {
            string current = volume;
            handles.Add(current);
            foreach (string part in path[volume.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                handles.Add(current);
            }
            return handles;
        }
        catch
        {
            handles.Dispose();
            throw;
        }
    }

    private static void RequireOpenedPath(SafeFileHandle file, string path)
    {
        string expected = @"\\?\" + path;
        var actual = new StringBuilder(expected.Length + 1);
        uint result = GetFinalPathNameByHandle(file, actual, (uint)actual.Capacity, 0);
        if (result != expected.Length || !SamePath(expected, actual.ToString()))
            throw new InvalidDataException("The launcher update path was redirected before opening.");
    }

    private sealed class DirectoryChain : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        internal void Add(string path)
        {
            // Opening directories for attributes and withholding FILE_SHARE_DELETE prevents path replacement.
            const uint readAttributes = 0x80;
            const uint openExisting = 3;
            const uint backupSemantics = 0x02000000;
            const uint openReparsePoint = 0x00200000;
            SafeFileHandle handle = OpenDirectory(@"\\?\" + path, readAttributes, FileShare.ReadWrite, IntPtr.Zero,
                openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
            _handles.Add(handle);
            if (handle.IsInvalid || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The launcher update directory could not be pinned safely.");
            RequireOpenedPath(handle, path);
        }

        public void Dispose()
        {
            for (int index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();
        }
    }

    internal static bool Overlaps(string first, string second) => SamePath(first, second)
        || first.StartsWith(Path.EndsInDirectorySeparator(second) ? second : second + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(Path.EndsInDirectorySeparator(first) ? first : first + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static bool SamePath(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(first, second);

    internal static string RequirePath(string path, bool directory, bool required)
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

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint pathSize, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle OpenDirectory(string name, uint access, FileShare sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
