using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;
using TheSandbox.Plugin.Distribution;
using TheSandbox.Plugin.Installation;
using Xunit;

namespace TheSandbox.Plugin.Tests;

public sealed class ReleaseCommitAuthorizationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommitRequiresTheCurrentPublicationAndUnexpiredTrust(bool advanceTrust)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        using var server = new MetadataFixture(root, signer, clock.GetUtcNow());
        using var transport = new DistributionHttpTransport(new Uri("https://127.0.0.1/"), null, server);
        string directory = Path.Combine(AppContext.BaseDirectory, "test-fixtures", Guid.NewGuid().ToString("N"));
        try
        {
            var client = new VerifiedDistributionClient(transport, root, directory, clock);
            var original = await client.GetReleaseAsync(default);
            using (await client.AcquireCommitPermitAsync(original, default)) { }
            if (advanceTrust)
            {
                server.SetTrust(2, revoked: true);
                await Assert.ThrowsAsync<InvalidDataException>(() => client.GetReleaseAsync(default));
            }
            else
            {
                // Latest itself is still fresh, but its release signing key expired.
                clock.Now = clock.Now.AddHours(2);
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => client.AcquireCommitPermitAsync(original, default));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RevocationAfterStagingRollsBackBeforeTheInstallationReceipt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        using var server = new MetadataFixture(root, signer, clock.GetUtcNow());
        using var transport = new DistributionHttpTransport(new Uri("https://127.0.0.1/"), null, server);
        string directory = Path.Combine(AppContext.BaseDirectory, "test-fixtures", Guid.NewGuid().ToString("N"));
        string game = Path.Combine(directory, "game");
        string workspace = Path.Combine(directory, "workspace");
        Directory.CreateDirectory(game);
        try
        {
            string local = Path.Combine(game, "settings.txt");
            await File.WriteAllTextAsync(local, "player");
            var client = new VerifiedDistributionClient(transport, root, Path.Combine(directory, "cache"), clock);
            var original = await client.GetReleaseAsync(default);
            var current = await ManagedInstallation.VerifyAsync(game, original.Files, default);
            var plan = InstallationPlanner.Create(original, current);
            var staged = await new InstallationStager(transport, workspace).StageAsync(plan, default);
            Assert.Single(staged.Files);

            server.SetTrust(2, revoked: true);
            await Assert.ThrowsAsync<InvalidDataException>(() => client.GetReleaseAsync(default));
            var transaction = new InstallationTransaction(workspace);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                transaction.ApplyAsync(staged, default, client.AcquireCommitPermitAsync));
            Assert.False(File.Exists(Path.Combine(game, DistributionProduct.ClientExecutable)));
            Assert.Equal("player", await File.ReadAllTextAsync(local));
            Assert.Null(await transaction.ReadInstalledAsync(game, default));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MetadataFixture : HttpMessageHandler
    {
        private readonly ECDsa root;
        private readonly DateTimeOffset start;
        private readonly ReleaseTrustKey key;
        private readonly Dictionary<string, (byte[] Content, string Signature)> responses = new();

        internal MetadataFixture(ECDsa root, ECDsa signer, DateTimeOffset start)
        {
            this.root = root;
            this.start = start;
            key = new(DetachedMetadataSignature.KeyId(signer), Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()),
                start.AddMinutes(-2), start.AddHours(1), false);
            var id = Guid.NewGuid();
            var identity = new ReleaseIdentity(id, "b14", 14, "0.1.0", DistributionProduct.WindowsX64,
                DistributionProduct.Direct3D12, null, 55, DistributionProduct.ClientExecutable, start.AddMinutes(-1), "", null);
            string hash = Digest("file"u8);
            var manifest = new FileManifest(FileManifest.CurrentSchemaVersion, DistributionProduct.GameId, identity,
                [new(DistributionProduct.ClientExecutable, 4, hash, hash)]);
            var manifestBytes = DistributionJson.WriteFileManifest(manifest);
            var patches = new PatchManifest(PatchManifest.CurrentSchemaVersion, id, Digest(manifestBytes), []);
            var patchBytes = DistributionJson.WritePatchManifest(patches, manifest, patches.ManifestHash);
            var latest = new LatestPublication(LatestPublication.CurrentSchemaVersion, DistributionProduct.GameId,
                DistributionProduct.ChannelId, identity.Platform, identity.GraphicsApi,
                new PublicationStamp(id, 1, start, patches.ManifestHash), manifestBytes.Length, Digest(patchBytes),
                patchBytes.Length, start, start.AddHours(4));
            Add("/latest", DistributionJson.WriteLatest(latest), DistributionDocumentKind.Latest, signer);
            Add($"/releases/{id:D}/manifest", manifestBytes, DistributionDocumentKind.FileManifest, signer);
            Add($"/releases/{id:D}/patches", patchBytes, DistributionDocumentKind.PatchManifest, signer);
            SetTrust(1, revoked: false);
        }

        internal void SetTrust(long revision, bool revoked)
        {
            var trust = new ReleaseTrustDocument(1, revision, start, start.AddDays(1), [key with { Revoked = revoked }]);
            Add("/trust", ReleaseTrust.Serialize(trust), DistributionDocumentKind.TrustKeys, root);
        }

        private void Add(string route, byte[] payload, DistributionDocumentKind kind, ECDsa signer) =>
            responses["/distribution/v1" + route] = (payload,
                DetachedMetadataSignature.Sign(payload, kind, DetachedMetadataSignature.KeyId(signer), signer));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string route = request.RequestUri!.AbsolutePath;
            string objectId = Digest("file"u8);
            if (route == "/distribution/v1/objects/" + objectId)
            {
                var blob = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("file"u8.ToArray()) };
                blob.Headers.ETag = new EntityTagHeaderValue("\"" + objectId + "\"");
                return Task.FromResult(blob);
            }

            var entry = responses[route];
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(entry.Content) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            response.Headers.Add("X-Distribution-Signature", entry.Signature);
            return Task.FromResult(response);
        }

        private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
