using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CollapseLauncher.Helper.Update;
using Velopack.Logging;
using Xunit;

namespace TheSandbox.Launcher.Update.Tests;

public sealed class LauncherUpdateTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly Uri Feed = new("https://updates-fixture.invalid/launcher-updates/windows-x64/");
    private const string PackageName = "TheSandbox.Launcher-2.0.0-thesandbox-stable-full.nupkg";
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _fixture = Path.Combine(AppContext.BaseDirectory, "UpdateVerification", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MissingEmbeddedRootDisablesSelfUpdateBeforeOpeningAnyLocator()
    {
        Assert.Null(TheSandboxLauncherUpdateSettings.ReadEmbedded(typeof(LauncherUpdateTests).Assembly));
        Assert.Null(TheSandboxLauncherUpdate.TryOpen(NullVelopackLogger.Instance));
        Assert.Null(TheSandboxLauncherUpdateSettings.Create(Feed.AbsoluteUri, null));
        Assert.Null(TheSandboxLauncherUpdateSettings.Create("http://updates-fixture.invalid/launcher-updates/", PublicKey()));
        Assert.Null(TheSandboxLauncherUpdateSettings.Create("https://user@updates-fixture.invalid/launcher-updates/", PublicKey()));
        Assert.Null(TheSandboxLauncherUpdateSettings.Create("https://updates-fixture.invalid/", PublicKey()));
        Assert.NotNull(TheSandboxLauncherUpdateSettings.Create(Feed.AbsoluteUri, PublicKey()));
    }

    [Fact]
    public void SignsTheExactPayloadWithThePinnedKeyAndDomain()
    {
        byte[] payload = Payload([1, 2, 3]);
        byte[] sig = Sign(payload);
        var parsed = Verify(payload, sig);
        Assert.Equal(PackageName, parsed.FileName);
        Assert.Equal(new Version(2, 0, 0), parsed.Version);
        Assert.Throws<InvalidDataException>(() => Verify([.. payload, (byte)' '], sig));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => TheSandboxLauncherUpdateManifest.Verify(payload, sig, other.ExportSubjectPublicKeyInfo(), Now));
        Assert.Throws<InvalidDataException>(() => Verify(payload, Sign(payload, "some-other-protocol\n")));
    }

    [Theory]
    [InlineData("CollapseLauncher", "thesandbox-stable", "win-x64", PackageName)]
    [InlineData("TheSandbox.Launcher", "stable", "win-x64", PackageName)]
    [InlineData("TheSandbox.Launcher", "thesandbox-stable", "linux-x64", PackageName)]
    [InlineData("TheSandbox.Launcher", "thesandbox-stable", "win-x64", "../" + PackageName)]
    [InlineData("TheSandbox.Launcher", "thesandbox-stable", "win-x64", "TheSandbox.Launcher-2.0.0-thesandbox-stable-delta.nupkg")]
    public void RejectsWrongProductChannelPlatformAndNoncanonicalNamesEvenWithValidSignature(string id, string channel,
        string platform, string fileName)
    {
        byte[] bytes = Payload([1, 2, 3], id, channel, platform, fileName);
        Assert.Throws<InvalidDataException>(() => Verify(bytes, Sign(bytes)));
    }

    [Fact]
    public void RejectsExpiringAndAmbiguousSignedMetadata()
    {
        byte[] expired = Payload([1, 2, 3], expiry: Now);
        Assert.Throws<InvalidDataException>(() => Verify(expired, Sign(expired)));
        byte[] active = Payload([1, 2, 3]);
        byte[] duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(active).Insert(1, "\"version\":\"2.0.0\","));
        Assert.Throws<InvalidDataException>(() => Verify(duplicate, Sign(duplicate)));
    }

    [Fact]
    public async Task FetchesOnlyItsOwnFeedAndVerifiesPackageWithoutAuthentication()
    {
        byte[] bytes = [11, 12, 13];
        byte[] metadata = Payload(bytes);
        byte[] signature = Sign(metadata);
        int requests = 0;
        using var source = Source((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Feed.Host, request.RequestUri!.Host);
            Assert.StartsWith(Feed.AbsolutePath, request.RequestUri.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(
                request.RequestUri.Segments[^1] switch { "latest.json" => metadata, "latest.sig" => signature,
                    PackageName => bytes, _ => throw new InvalidOperationException() }) });
        });
        var offer = Assert.IsType<TheSandboxLauncherUpdateOffer>(await source.CheckAsync(Now, default));
        using var output = new MemoryStream();
        var progress = new List<int>();
        await source.DownloadAsync(offer.Manifest, output, progress.Add, default);
        Assert.Equal(bytes, output.ToArray());
        Assert.Equal(0, progress[0]);
        Assert.Equal(100, progress[^1]);
        Assert.Equal(3, requests);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("short")]
    [InlineData("extra")]
    [InlineData("corrupt")]
    public async Task RejectsUnsafePackageResponsesWithoutReportingCompletion(string kind)
    {
        using var source = Source((_, _) => Task.FromResult(kind == "redirect"
            ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://upstream.invalid/") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NonSeekable(kind switch
            {
                "short" => [1, 2], "extra" => [1, 2, 3, 4], _ => [1, 2, 4]
            })) }));
        byte[] payload = Payload([1, 2, 3]);
        var release = Verify(payload, Sign(payload));
        using var output = new MemoryStream();
        var seen = new List<int>();
        var error = await Record.ExceptionAsync(() => source.DownloadAsync(release, output, seen.Add, default));
        Assert.True(error is IOException or InvalidDataException);
        Assert.DoesNotContain(100, seen);
    }

    [Fact]
    public async Task RechecksLocalPackageBytesAndItsVelopackIdentityBeforeApply()
    {
        byte[] package = BuildPackage("TheSandbox.Launcher", "thesandbox-stable");
        byte[] payload = Payload(package);
        var release = Verify(payload, Sign(payload));
        string path = WritePackage(package);
        using (var stream = File.OpenRead(path))
        {
            var asset = await TheSandboxLauncherUpdateFiles.VerifyAssetAsync(stream, release, default);
            Assert.Equal("TheSandbox.Launcher", asset.PackageId);
            Assert.Equal(PackageName, asset.FileName);
            Assert.Equal(release.Sha256, asset.SHA256);
            Assert.Throws<IOException>(() => File.WriteAllBytes(path, [1]));
        }

        package[^1] ^= 0x7f;
        WritePackage(package);
        using (var stream = File.OpenRead(path))
            await Assert.ThrowsAsync<InvalidDataException>(() => TheSandboxLauncherUpdateFiles.VerifyAssetAsync(stream, release, default));

        byte[] wrongChannel = BuildPackage("TheSandbox.Launcher", "stable");
        byte[] wrongPayload = Payload(wrongChannel);
        var ownerApprovedAgain = Verify(wrongPayload, Sign(wrongPayload));
        WritePackage(wrongChannel);
        using (var stream = File.OpenRead(path))
            await Assert.ThrowsAsync<InvalidDataException>(() => TheSandboxLauncherUpdateFiles.VerifyAssetAsync(stream, ownerApprovedAgain, default));
    }

    [Fact]
    public async Task WorkerIndependentlyChecksTheSignedHandoffAndCommit()
    {
        byte[] payload = Payload([1, 2, 3]);
        byte[] signature = Sign(payload);
        var offer = new TheSandboxLauncherUpdateOffer(Verify(payload, signature), payload, signature);
        using var pipe = new MemoryStream();
        await TheSandboxLauncherUpdateHandoff.SendAsync(pipe, offer, default);
        await TheSandboxLauncherUpdateHandoff.SignalAsync(pipe, TheSandboxLauncherUpdateHandoff.Commit, default);
        pipe.Position = 0;
        var release = await TheSandboxLauncherUpdateHandoff.ReadAsync(pipe, _signer.ExportSubjectPublicKeyInfo(), Now, default);
        Assert.Equal(offer.Manifest, release);
        await TheSandboxLauncherUpdateHandoff.RequireSignalAsync(pipe, TheSandboxLauncherUpdateHandoff.Commit, default);

        byte[] changed = pipe.ToArray();
        changed[10] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => TheSandboxLauncherUpdateHandoff.ReadAsync(new MemoryStream(changed),
            _signer.ExportSubjectPublicKeyInfo(), Now, default));
        changed[7] = 0xff;
        await Assert.ThrowsAsync<InvalidDataException>(() => TheSandboxLauncherUpdateHandoff.ReadAsync(new MemoryStream(changed),
            _signer.ExportSubjectPublicKeyInfo(), Now, default));

        await Assert.ThrowsAsync<InvalidDataException>(() => TheSandboxLauncherUpdateHandoff.RequireSignalAsync(
            new MemoryStream([TheSandboxLauncherUpdateHandoff.Ready]), TheSandboxLauncherUpdateHandoff.Commit, default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => TheSandboxLauncherUpdateHandoff.RequireSignalAsync(
            new MemoryStream(), TheSandboxLauncherUpdateHandoff.Commit, default));
    }

    [Fact]
    public void PinsThePackageDirectoryChainWithoutBlockingFilesInsideIt()
    {
        string directory = Path.Combine(_fixture, "packages");
        Directory.CreateDirectory(directory);
        string package = Path.Combine(directory, "fixture.nupkg");
        File.WriteAllBytes(package, [1]);
        using (TheSandboxLauncherUpdateFiles.PinDirectoryChain(directory))
        using (TheSandboxLauncherUpdateFiles.OpenStableRead(package))
        {
            File.WriteAllBytes(Path.Combine(directory, "replacement"), [2]);
            var replacementFailure = Record.Exception(() => File.Move(
                Path.Combine(directory, "replacement"), package, overwrite: true));
            Assert.True(replacementFailure is IOException or UnauthorizedAccessException);
            var renameFailure = Record.Exception(() => Directory.Move(directory, Path.Combine(_fixture, "renamed")));
            Assert.True(renameFailure is IOException or UnauthorizedAccessException);
        }
        Directory.Move(directory, Path.Combine(_fixture, "renamed"));
    }

    private static byte[] BuildPackage(string actualId, string actualChannel)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var descriptor = new StreamWriter(zip.CreateEntry(actualId + ".nuspec").Open());
            descriptor.Write($"<package><metadata><id>{actualId}</id><version>2.0.0</version><channel>{actualChannel}</channel></metadata></package>");
        }
        return bytes.ToArray();
    }

    private string WritePackage(byte[] bytes)
    {
        Directory.CreateDirectory(_fixture);
        string path = Path.Combine(_fixture, PackageName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Payload(byte[] content, string packageId = "TheSandbox.Launcher", string channel = "thesandbox-stable",
        string platform = "win-x64", string fileName = PackageName, DateTimeOffset? expiry = null) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, packageId, channel, platform, version = "2.0.0", fileName, size = content.Length,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(content)), publishedAt = Now.AddHours(-1).ToUnixTimeSeconds(),
            expiresAt = (expiry ?? Now.AddDays(10)).ToUnixTimeSeconds(), notes = "Fixture release"
        });

    private byte[] Sign(byte[] bytes, string domain = "TheSandbox.Launcher.Update.v1\n") => Encoding.ASCII.GetBytes(Convert.ToBase64String(
        _signer.SignData([.. Encoding.ASCII.GetBytes(domain), .. bytes], HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));

    private string PublicKey() => Convert.ToBase64String(_signer.ExportSubjectPublicKeyInfo());

    private TheSandboxLauncherUpdateManifest Verify(byte[] payload, byte[] signature) =>
        TheSandboxLauncherUpdateManifest.Verify(payload, signature, _signer.ExportSubjectPublicKeyInfo(), Now);

    private TheSandboxLauncherUpdateSource Source(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(TheSandboxLauncherUpdateSettings.Create(Feed.AbsoluteUri, PublicKey())!, new TestTransport(send));

    public void Dispose()
    {
        _signer.Dispose();
        if (Directory.Exists(_fixture)) Directory.Delete(_fixture, recursive: true);
    }

    private sealed class TestTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
