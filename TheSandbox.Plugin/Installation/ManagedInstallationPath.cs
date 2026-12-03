using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TheSandbox.Distribution.Contracts;

namespace TheSandbox.Plugin.Installation;

internal static partial class ManagedInstallationPath
{
    private const string ExtendedPathPrefix = @"\\?\";
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint Overlapped = 0x40000000;
    private const uint SequentialScan = 0x08000000;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;

    internal static string ValidateRoot(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The game installation requires Windows.");
        if (directory is not { Length: >= 3 } || !char.IsAsciiLetter(directory[0]) || directory[1] != ':'
            || directory[2] is not ('/' or '\\') || directory.AsSpan(2).Contains(':'))
            throw new InvalidDataException("The game installation requires an absolute local drive path.");

        var separators = new[] { '/', '\\' };
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (string part in directory[3..].Split(separators, StringSplitOptions.RemoveEmptyEntries))
            if (part[^1] is ' ' or '.' || part.IndexOfAny(invalid) >= 0)
                throw new InvalidDataException("The game installation path contains an ambiguous Windows name.");

        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string drive = Path.GetPathRoot(fullPath)!;
        if (new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram))
            throw new InvalidDataException("The game installation requires an accessible local drive.");

        CheckType(drive, directory: true, allowMissing: false);
        string current = drive;
        foreach (string part in fullPath[drive.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            CheckType(current, directory: true);
        }

        return fullPath;
    }

    internal static string ResolveFile(string directory, string relativePath) =>
        ResolveFileUnderValidatedRoot(ValidateRoot(directory), relativePath);

    internal static string ResolveFileUnderValidatedRoot(string root, string relativePath)
    {
        ManagedPath.Validate(relativePath);
        string[] components = relativePath.Split('/');
        string path = root;
        for (int index = 0; index < components.Length; index++)
        {
            path = Path.Combine(path, components[index]);
            CheckType(path, directory: index < components.Length - 1);
        }

        return path;
    }

    internal static FileStream? OpenForVerification(string fullPath)
    {
        string expected = ExtendedPathPrefix + fullPath;
        SafeFileHandle handle = OpenFile(expected, GenericRead, FileShare.Read, 0, OpenExisting,
            OpenReparsePoint | Overlapped | SequentialScan, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is FileNotFound or PathNotFound) return null;
            throw new IOException("A managed file could not be opened for verification.", new Win32Exception(error));
        }

        try
        {
            if (!ReadInformation(handle, out FileInformation information))
                throw new IOException("The managed file identity could not be verified.", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (((FileAttributes)information.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || information.HardLinkCount != 1 || !MatchesOpenedPath(handle, expected))
                throw new InvalidDataException("A managed file has an unsafe path or filesystem identity.");

            return new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void CheckType(string path, bool directory, bool allowMissing = true)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new InvalidDataException("The game installation path crosses a redirect or uses an unexpected file type.");
        }
        catch (IOException error) when (allowMissing && error is FileNotFoundException or DirectoryNotFoundException) { }
    }

    private static unsafe bool MatchesOpenedPath(SafeFileHandle handle, string expected)
    {
        // Check the opened handle before hashing in case another process replaced a directory after path validation.
        var actual = new char[expected.Length + 1];
        uint length;
        fixed (char* buffer = actual)
            length = GetFinalPath(handle, buffer, (uint)actual.Length, 0);
        return length == expected.Length && actual.AsSpan(0, (int)length).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, HardLinkCount, IndexHigh, IndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle OpenFile(string path, uint access, FileShare share, nint security, uint mode,
        uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadInformation(SafeFileHandle handle, out FileInformation information);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW")]
    private static unsafe partial uint GetFinalPath(SafeFileHandle handle, char* path, uint capacity, uint flags);
}
