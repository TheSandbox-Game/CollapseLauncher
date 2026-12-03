using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using CollapseLauncher.Helper.Update;
using Microsoft.Win32.SafeHandles;
using Velopack;
using Velopack.NuGet;
using static CollapseLauncher.Helper.Update.TheSandboxLauncherUpdateFiles;

namespace TheSandbox.Launcher.UpdateWorker;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not [var pidText] ||
            !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0) return 1;

        byte[]? pin = TheSandboxLauncherUpdateSettings.ReadPinnedKey(Assembly.GetExecutingAssembly());
        if (pin == null) return 1;

        try
        {
            using var parent = OpenParent(pid);
            string launcher = RequirePath(parent.MainModule?.FileName ?? "", directory: false, required: true);
            string current = Path.GetDirectoryName(launcher)!;
            string root = Path.GetDirectoryName(current)!;
            if (!SamePath(Path.GetFileName(current), "current") || !SamePath(Path.GetFileName(launcher), "CollapseLauncher.exe")
                || FileVersionInfo.GetVersionInfo(launcher).ProductName != "TheSandbox Launcher"
                || Overlaps(root, RequirePath(Environment.ProcessPath ?? "", directory: false, required: true))) return 1;

            string updater = RequirePath(Path.Combine(root, "Update.exe"), directory: false, required: true);
            string packages = RequirePath(Path.Combine(root, "packages"), directory: true, required: true);
            using var directories = PinDirectoryChain(packages);
            string installedPath = Path.Combine(current, "sq.version");
            var installed = ReadInstalledManifest(installedPath);
            using var timeout = new CancellationTokenSource(TheSandboxLauncherUpdateHandoff.Timeout);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var release = await TheSandboxLauncherUpdateHandoff.ReadAsync(input, pin, DateTimeOffset.UtcNow, timeout.Token);
            if (!IsNewerThanInstalled(release, installed)) return 1;

            string packagePath = Path.Combine(packages, release.FileName);
            using var package = OpenStableRead(packagePath);
            await VerifyAssetAsync(package, release, timeout.Token);
            if (parent.HasExited) return 1;

            await TheSandboxLauncherUpdateHandoff.SignalAsync(output, TheSandboxLauncherUpdateHandoff.Ready, timeout.Token);
            await TheSandboxLauncherUpdateHandoff.RequireSignalAsync(input, TheSandboxLauncherUpdateHandoff.Commit, timeout.Token);
            timeout.CancelAfter(TheSandboxLauncherUpdateHandoff.Timeout);
            await parent.WaitForExitAsync(timeout.Token);
            if (!IsNewerThanInstalled(release, ReadInstalledManifest(installedPath))) return 1;
            release.RequireFresh(DateTimeOffset.UtcNow);

            // Velopack reopens the package by its path, so keep our read-only handle until its process exits.
            using var update = StartUpdater(updater, root, packages, packagePath);
            await update.WaitForExitAsync();
            return update.ExitCode;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception
            or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or System.Xml.XmlException)
        {
            return 1;
        }
    }

    private static PackageManifest ReadInstalledManifest(string path)
    {
        using var file = OpenStableRead(path);
        if (file.Length is <= 0 or > 64 * 1024) throw new InvalidDataException("Invalid installed launcher manifest size.");
        return PackageManifest.ParseFromFile(path);
    }

    private static bool IsNewerThanInstalled(TheSandboxLauncherUpdateManifest release, PackageManifest installed) =>
        installed.Id == TheSandboxLauncherUpdateManifest.PackageId && installed.Channel == TheSandboxLauncherUpdateManifest.Channel
        && installed.Version != null && SemanticVersion.Parse(release.Version.ToString(3)) > installed.Version;

    private static Process StartUpdater(string updater, string root, string packages, string packagePath)
    {
        using var pinnedUpdater = OpenStableRead(updater);
        string log = RequirePath(Path.Combine(AppContext.BaseDirectory, "VelopackApply.log"), directory: false, required: false);
        var start = new ProcessStartInfo(updater) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        foreach (string value in new[] { "--log", log, "--rootDir", root, "--packageDir", packages, "apply", "--package", packagePath })
            start.ArgumentList.Add(value);
        return Process.Start(start) ?? throw new IOException("Could not start the installed Velopack updater.");
    }

    private static Process OpenParent(int pid)
    {
        if (FindParentId() != (uint)pid) throw new InvalidDataException("The update worker did not come from the expected process.");
        using var self = Process.GetCurrentProcess();
        var parent = Process.GetProcessById(pid);
        try
        {
            _ = parent.SafeHandle;
            if (parent.HasExited || parent.StartTime >= self.StartTime) throw new InvalidDataException("The launcher parent is unavailable.");
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static uint FindParentId()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return 0;
        var item = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref item)) return 0;
        do
        {
            if (item.ProcessId == (uint)Environment.ProcessId) return item.ParentId;
        } while (Process32Next(snapshot, ref item));
        return 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeap;
        public uint ModuleId, Threads, ParentId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    private sealed class SnapshotHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SnapshotHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll")]
    private static extern SnapshotHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Process32First(SnapshotHandle snapshot, ref ProcessEntry item);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Process32Next(SnapshotHandle snapshot, ref ProcessEntry item);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
