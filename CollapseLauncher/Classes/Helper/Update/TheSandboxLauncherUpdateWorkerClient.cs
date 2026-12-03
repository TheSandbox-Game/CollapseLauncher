using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static CollapseLauncher.Helper.Update.TheSandboxLauncherUpdateFiles;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal static class TheSandboxLauncherUpdateWorkerClient
{
    private const long MaximumWorkerBytes = 32 * 1024 * 1024;

    internal static bool IsAvailable(string appDirectory)
    {
        try
        {
            string path = RequirePath(GetWorkerPath(appDirectory), directory: false, required: true);
            return new FileInfo(path).Length is > 0 and <= MaximumWorkerBytes;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task HandoffAsync(string appRoot, string appDirectory, TheSandboxLauncherUpdateOffer offer,
        CancellationToken token)
    {
        string source = GetWorkerPath(appDirectory);
        using var sourceDirectories = PinDirectoryChain(Path.GetDirectoryName(source)!);
        using var workerFile = OpenStableRead(source);
        if (workerFile.Length is <= 0 or > MaximumWorkerBytes)
            throw new InvalidDataException("The installed launcher update worker has an invalid size.");

        byte[] expected = await SHA256.HashDataAsync(workerFile, token).ConfigureAwait(false);
        workerFile.Position = 0;
        string directory = GetWorkerDirectory(appRoot, Convert.ToHexStringLower(expected));
        using var workerDirectories = PinDirectoryChain(directory);
        string executable = RequirePath(Path.Combine(directory, TheSandboxLauncherUpdateHandoff.WorkerName), directory: false, required: false);
        if (!File.Exists(executable))
        {
            string staging = RequirePath(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part"), directory: false, required: false);
            try
            {
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                    FileOptions.Asynchronous))
                    await workerFile.CopyToAsync(output, token).ConfigureAwait(false);
                File.Move(staging, executable, overwrite: false);
            }
            finally { File.Delete(RequirePath(staging, directory: false, required: false)); }
        }

        // Keep the worker binary locked from verification through child process creation.
        using var workerCopy = OpenStableRead(executable);
        if (workerCopy.Length != workerFile.Length)
            throw new InvalidDataException("The launcher update worker copy is invalid.");
        byte[] actual = await SHA256.HashDataAsync(workerCopy, token).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new InvalidDataException("The launcher update worker copy is invalid.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardInputEncoding = Encoding.ASCII
        };
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var process = Process.Start(start) ?? throw new IOException("Could not start the launcher update worker.");
        using var input = process.StandardInput.BaseStream;
        using var outputPipe = process.StandardOutput.BaseStream;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TheSandboxLauncherUpdateHandoff.Timeout);
        await TheSandboxLauncherUpdateHandoff.SendAsync(input, offer, timeout.Token).ConfigureAwait(false);
        await TheSandboxLauncherUpdateHandoff.RequireSignalAsync(outputPipe, TheSandboxLauncherUpdateHandoff.Ready, timeout.Token)
            .ConfigureAwait(false);
        offer.Manifest.RequireFresh(DateTimeOffset.UtcNow);
        token.ThrowIfCancellationRequested();
        await TheSandboxLauncherUpdateHandoff.SignalAsync(input, TheSandboxLauncherUpdateHandoff.Commit, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static string GetWorkerPath(string appDirectory) => Path.Combine(appDirectory, "LauncherUpdate", TheSandboxLauncherUpdateHandoff.WorkerName);

    private static string GetWorkerDirectory(string appRoot, string hash)
    {
        string profile = RequirePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), directory: true, required: true);
        string candidate = Path.Combine(profile, "TheSandbox", "Launcher", "UpdateWorkers", hash);
        if (Overlaps(appRoot, candidate)) throw new InvalidDataException("The launcher update worker must run outside the Velopack root.");
        foreach (string part in new[] { "TheSandbox", "Launcher", "UpdateWorkers", hash })
        {
            profile = RequirePath(Path.Combine(profile, part), directory: true, required: false);
            Directory.CreateDirectory(profile);
            RequirePath(profile, directory: true, required: true);
        }
        return profile;
    }
}
