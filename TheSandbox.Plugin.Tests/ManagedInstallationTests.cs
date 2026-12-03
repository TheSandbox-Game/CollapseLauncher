using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Plugin.Installation;
using Xunit;

namespace TheSandbox.Plugin.Tests;

public sealed class ManagedInstallationTests : IDisposable
{
    private readonly string fixtures = Path.Combine(AppContext.BaseDirectory, "VerificationData", Guid.NewGuid().ToString("N"));
    private readonly List<string> junctions = [];

    private string Root => Path.Combine(fixtures, "Install");

    [Fact]
    public async Task MissingInstallationReportsOnlyManifestPathsWithoutCreatingFolders()
    {
        var result = await ManagedInstallation.VerifyManifestAsync(Root, Manifest(Entry("Data/resource.bin", [21])), default);

        Assert.False(result.IsComplete);
        Assert.False(result.HasMatchingFiles);
        Assert.False(Directory.Exists(Root));
        Assert.All(result.Files, item =>
        {
            Assert.Equal(ManagedFileState.Missing, item.State);
            Assert.Null(item.LocalSize);
            Assert.Null(item.LocalSha256);
        });
    }

    [Fact]
    public async Task ReusesMatchingFilesAndChecksHashesForSameSizeDamage()
    {
        var manifest = Manifest(Entry("Data/resource.bin", [9, 8]), Entry("Data/corrupt.dat", [5, 6]),
            Entry("Data/missing.bin", [4]), Entry("Data/size.bin", [3]), Entry("Data/zero.bin", []));
        Write("Game.exe", [1, 2, 3]);
        Write("Data/resource.bin", [9, 8]);
        Write("Data/corrupt.dat", [5, 7]);
        Write("Data/size.bin", [3, 5]);
        Write("Data/zero.bin", []);
        Write("saves/world.save", [90, 91]);
        using var lockedSave = File.Open(Path.Combine(Root, "saves", "world.save"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var progress = new List<ManagedVerificationProgress>();

        var result = await ManagedInstallation.VerifyManifestAsync(Root, manifest, default, new InlineProgress(progress.Add));
        Assert.False(result.IsComplete);
        Assert.True(result.HasMatchingFiles);
        Assert.Equal(Path.GetFullPath(Root), result.RootPath);
        Assert.Equal([ManagedFileState.Verified, ManagedFileState.Verified, ManagedFileState.Changed,
            ManagedFileState.Missing, ManagedFileState.Changed, ManagedFileState.Verified], result.Files.Select(check => check.State));
        Assert.Equal(Hash([5, 7]), result.Files[2].LocalSha256);
        Assert.Equal(2, result.Files[4].LocalSize);
        Assert.Null(result.Files[4].LocalSha256);
        Assert.Equal(6, progress.Count);
        Assert.Equal(new ManagedVerificationProgress(6, 6, "Data/zero.bin"), progress[^1]);
        Assert.Equal(2, lockedSave.Length);

        var update = await ManagedInstallation.VerifyManifestAsync(Root, manifest, default, hashChangedSizeFiles: true);
        Assert.Equal(Hash([3, 5]), update.Files[4].LocalSha256);
        Write("Data/corrupt.dat", [5, 6]);
        Write("Data/missing.bin", [4]);
        Write("Data/size.bin", [3]);
        Assert.True((await ManagedInstallation.VerifyManifestAsync(Root, manifest, default)).IsComplete);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData(@"C:drive-relative")]
    [InlineData(@"C:\Game:stream")]
    [InlineData(@"C:\path\..\Game")]
    [InlineData(@"C:\path\Game.")]
    [InlineData(@"\\example.invalid\share")]
    [InlineData(@"\\?\C:\Game")]
    [InlineData(@"\\.\C:\Game")]
    public void RejectsAlternateOrNonlocalInstallationRoots(string candidate) =>
        Assert.Throws<InvalidDataException>(() => ManagedInstallationPath.ValidateRoot(candidate));

    [Theory]
    [InlineData("../outside.bin")]
    [InlineData("C:/absolute.bin")]
    [InlineData("Data/asset:stream")]
    [InlineData("Data/NUL.txt")]
    [InlineData("saves/world.save")]
    [InlineData("schematics/private.json")]
    public void RejectsPathsOutsideManagedScope(string relativePath) =>
        Assert.Throws<InvalidDataException>(() => ManagedInstallationPath.ResolveFile(Root, relativePath));

    [Fact]
    public async Task RejectsAFileAsADirectoryOrADirectoryAsAManagedFile()
    {
        Write("Data", [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedInstallation.VerifyManifestAsync(Root,
            Manifest(Entry("Data/resource.bin", [2])), default));

        Directory.CreateDirectory(Path.Combine(Root, "Game.exe"));
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedInstallation.VerifyManifestAsync(Root, Manifest(), default));
    }

    [Fact]
    public async Task RejectsRedirectedRootDescendantsAndLeafPaths()
    {
        Directory.CreateDirectory(Root);
        string external = Path.Combine(fixtures, "Outside");
        Directory.CreateDirectory(external);
        string externalFile = Path.Combine(external, "Game.exe");
        File.WriteAllBytes(externalFile, [1, 2, 3]);

        string redirectedRoot = Path.Combine(fixtures, "RedirectedRoot");
        CreateJunction(redirectedRoot, external);
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedInstallation.VerifyManifestAsync(redirectedRoot, Manifest(), default));
        CreateJunction(Path.Combine(Root, "Data"), external);
        Assert.Throws<InvalidDataException>(() => ManagedInstallationPath.ResolveFile(Root, "Data/Game.exe"));
        CreateJunction(Path.Combine(Root, "Game.exe"), external);
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedInstallation.VerifyManifestAsync(Root, Manifest(), default));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(externalFile));
    }

    [Fact]
    public async Task RejectsHardLinkedFileEvenWhenItsHashMatches()
    {
        Write("saves/shared-data", [1, 2, 3]);
        string outside = Path.Combine(Root, "saves", "shared-data");
        string managed = Path.Combine(Root, "Game.exe");
        Assert.True(CreateHardLink(managed, outside, 0), $"CreateHardLink error {Marshal.GetLastPInvokeError()}");

        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedInstallation.VerifyManifestAsync(Root, Manifest(), default));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(outside));
    }

    [Fact]
    public void RejectsADirectoryRedirectIntroducedAfterResolvingTheManagedPath()
    {
        string path = ManagedInstallationPath.ResolveFile(Root, "Data/Game.exe");
        string outside = Path.Combine(fixtures, "Outside");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "Game.exe"), [1, 2, 3]);
        CreateJunction(Path.Combine(Root, "Data"), outside);

        Assert.Throws<InvalidDataException>(() => ManagedInstallationPath.OpenForVerification(path));
    }

    [Fact]
    public async Task CancellationPreservesFilesAndStopsPriorToScanningFurtherEntries()
    {
        using var cancellation = new CancellationTokenSource();
        Write("Game.exe", [1, 2, 3]);
        Write("Data/resource.bin", [0]);
        var manifest = Manifest(Entry("Data/resource.bin", [0]));
        int visited = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagedInstallation.VerifyManifestAsync(Root, manifest,
            cancellation.Token, new InlineProgress(status =>
            {
                visited = status.CompletedFiles;
                cancellation.Cancel();
            })));
        Assert.Equal(1, visited);
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(Path.Combine(Root, "Data", "resource.bin")));
    }

    private static FileManifest Manifest(params ManifestFile[] files) => new(FileManifest.CurrentSchemaVersion,
        DistributionProduct.GameId, new ReleaseIdentity(Guid.NewGuid(), "b1", 1, "0.1.0", DistributionProduct.WindowsX64,
            DistributionProduct.Direct3D12, null, 1, DistributionProduct.ClientExecutable, DateTimeOffset.UtcNow, "", null),
        [Entry(DistributionProduct.ClientExecutable, [1, 2, 3]), .. files]);

    private static ManifestFile Entry(string relativePath, byte[] bytes)
    {
        string hash = Hash(bytes);
        return new ManifestFile(relativePath, bytes.Length, hash, hash);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private void Write(string relativePath, byte[] bytes)
    {
        string path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void CreateJunction(string path, string target)
    {
        string windowsShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(windowsShell) { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["SANDBOX_FIXTURE_JUNCTION"] = path;
        start.Environment["SANDBOX_FIXTURE_TARGET"] = target;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:SANDBOX_FIXTURE_JUNCTION "
            + "-Target $env:SANDBOX_FIXTURE_TARGET -ErrorAction Stop | Out-Null");
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(10_000), "Timed out creating the fixture junction.");
        Assert.Equal(0, process.ExitCode);
        junctions.Add(path);
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
    }

    public void Dispose()
    {
        foreach (string junction in junctions)
            Directory.Delete(junction, recursive: false);
        if (Directory.Exists(fixtures)) Directory.Delete(fixtures, recursive: true);
    }

    private sealed class InlineProgress(Action<ManagedVerificationProgress> callback) : IProgress<ManagedVerificationProgress>
    {
        public void Report(ManagedVerificationProgress value) => callback(value);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string target, nint security);
}
