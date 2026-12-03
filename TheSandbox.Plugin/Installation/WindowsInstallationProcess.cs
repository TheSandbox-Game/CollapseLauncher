using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TheSandbox.Distribution.Contracts;

namespace TheSandbox.Plugin.Installation;

internal static partial class WindowsInstallationProcess
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int InvalidParameter = 87;

    internal static void RequireStopped(string root)
    {
        if (IsRunning(root))
            throw new InvalidOperationException("Close TheSandbox before modifying this installation.");
    }

    internal static bool IsRunning(string gameRoot)
    {
        string expected = Path.Combine(ManagedInstallationPath.ValidateRoot(gameRoot), DistributionProduct.ClientExecutable);
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(DistributionProduct.ClientExecutable));
        try
        {
            foreach (Process candidate in candidates)
                if (string.Equals(expected, ReadRunningPath(candidate), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        finally
        {
            foreach (Process candidate in candidates) candidate.Dispose();
        }
    }

    private static unsafe string? ReadRunningPath(Process process)
    {
        using SafeProcessHandle handle = OpenProcess(QueryLimitedInformation, 0, process.Id);
        if (handle.IsInvalid)
        {
            int failure = Marshal.GetLastPInvokeError();
            if (failure == InvalidParameter || process.HasExited) return null;
            throw CannotInspect(failure);
        }

        var path = new char[32768];
        uint length = (uint)path.Length;
        fixed (char* buffer = path)
        {
            if (QueryImagePath(handle, 0, buffer, ref length) != 0)
            {
                ReadOnlySpan<char> file = path.AsSpan(0, (int)length);
                return (file.StartsWith(@"\\?\", StringComparison.Ordinal) ? file[4..] : file).ToString();
            }
        }

        int error = Marshal.GetLastPInvokeError();
        if (error == InvalidParameter || process.HasExited) return null;
        throw CannotInspect(error);
    }

    private static IOException CannotInspect(int code) =>
        new("Could not check whether the TheSandbox installation is running.", new Win32Exception(code));

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint desiredAccess, int inheritHandle, int processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    private static unsafe partial int QueryImagePath(SafeProcessHandle process, uint flags, char* buffer, ref uint length);
}
