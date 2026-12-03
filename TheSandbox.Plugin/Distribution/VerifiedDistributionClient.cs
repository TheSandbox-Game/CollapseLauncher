using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;

namespace TheSandbox.Plugin.Distribution;

/// <summary>A release that passed all four signature and channel checks.</summary>
internal sealed record VerifiedDistributionRelease(
    VerifiedPublication Publication, VerifiedFileManifest Files, PatchManifest Patches, bool FromCache)
{
    internal DistributionHighWater? CommitCheckpoint { get; init; }
    internal DateTimeOffset CommitExpiresAt { get; init; }
}

/// <summary>Verifies Distribution metadata using a trusted public key supplied by the launcher.</summary>
internal sealed class VerifiedDistributionClient
{
    private readonly DistributionHttpTransport _transport;
    private readonly DistributionMetadataCache _cache;
    private readonly byte[] _publicRoot;
    private readonly long _minimumTrustRevision;
    private readonly TimeProvider _clock;
    private readonly ManifestLimits _limits;

    internal VerifiedDistributionClient(DistributionHttpTransport transport, ECDsa pinnedRoot, string profileCacheDirectory,
        TimeProvider? clock = null, long minimumTrustRevision = 1, ManifestLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(pinnedRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumTrustRevision);

        string rootId = DetachedMetadataSignature.KeyId(pinnedRoot);
        _publicRoot = pinnedRoot.ExportSubjectPublicKeyInfo();
        _cache = new DistributionMetadataCache(profileCacheDirectory, rootId);
        _transport = transport;
        _minimumTrustRevision = minimumTrustRevision;
        _clock = clock ?? TimeProvider.System;
        _limits = limits ?? ManifestLimits.Default;
        _limits.Validate();
    }

    internal async Task<VerifiedDistributionRelease> GetReleaseAsync(CancellationToken token)
    {
        using FileStream lease = await _cache.AcquireAsync(token).ConfigureAwait(false);
        var checkpoint = await _cache.ReadCheckpointAsync(token).ConfigureAwait(false);
        using var root = ECDsa.Create();
        root.ImportSubjectPublicKeyInfo(_publicRoot, out _);
        try
        {
            return await FetchAsync(root, checkpoint, token).ConfigureAwait(false);
        }
        catch (DistributionMetadataUnavailableException)
        {
            token.ThrowIfCancellationRequested();

            // The online attempt may already have advanced trust (including revocations)
            // or publication. A stale snapshot cannot undo either of those durable observations.
            var accepted = await _cache.ReadCheckpointAsync(token).ConfigureAwait(false);
            if (accepted?.Publication is not { } latestCheckpoint)
                throw;

            var saved = await _cache.ReadSnapshotAsync(token).ConfigureAwait(false);
            if (saved is null)
                throw;

            var trust = VerifyTrust(saved.Trust, root, accepted.Trust);
            if (trust.Checkpoint != accepted.Trust)
                throw new InvalidDataException("Cached trust does not match the Distribution checkpoint.");

            var publication = VerifyLatest(saved.Latest, trust, latestCheckpoint);
            if (publication.Checkpoint != latestCheckpoint)
                throw new InvalidDataException("Cached publication does not match the Distribution checkpoint.");

            var files = VerifyFiles(saved.Files, publication, trust);
            var patches = VerifyPatches(saved.Patches, publication, files, trust);
            token.ThrowIfCancellationRequested();
            return AuthorizeCommit(new VerifiedDistributionRelease(publication, files, patches, FromCache: true),
                trust.Checkpoint, saved.Trust, saved.Latest, saved.Files, saved.Patches);
        }
    }

    private async Task<VerifiedDistributionRelease> FetchAsync(ECDsa root, DistributionHighWater? accepted,
        CancellationToken token)
    {
        var trustDocument = await FetchDocumentAsync(() => _transport.GetTrustAsync(token), token).ConfigureAwait(false);
        var trust = VerifyTrust(trustDocument, root, accepted?.Trust);
        if (accepted?.Trust != trust.Checkpoint)
        {
            accepted = new DistributionHighWater(trust.Checkpoint, accepted?.Publication);
            // Once verified, commit high-water regardless of UI cancellation or incomplete subsequent fetches.
            await _cache.WriteCheckpointAsync(accepted).ConfigureAwait(false);
        }

        var latestDocument = await FetchDocumentAsync(() => _transport.GetLatestAsync(token), token).ConfigureAwait(false);
        var publication = VerifyLatest(latestDocument, trust, accepted?.Publication);
        if (accepted?.Publication != publication.Checkpoint)
        {
            accepted = new DistributionHighWater(trust.Checkpoint, publication.Checkpoint);
            await _cache.WriteCheckpointAsync(accepted).ConfigureAwait(false);
        }

        LatestPublication latest = publication.Latest;
        Guid releaseId = latest.Publication.ReleaseId;
        var fileDocument = await FetchDocumentAsync(() => _transport.GetFileManifestAsync(releaseId,
            latest.ManifestSize, latest.Publication.ManifestHash, token), token).ConfigureAwait(false);
        var files = VerifyFiles(fileDocument, publication, trust);
        var patchDocument = await FetchDocumentAsync(() => _transport.GetPatchManifestAsync(releaseId,
            latest.PatchesSize, latest.PatchesHash, token), token).ConfigureAwait(false);
        var patches = VerifyPatches(patchDocument, publication, files, trust);

        await _cache.WriteSnapshotAsync(new DistributionMetadataSnapshot(trustDocument, latestDocument,
            fileDocument, patchDocument), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return AuthorizeCommit(new VerifiedDistributionRelease(publication, files, patches, FromCache: false),
            trust.Checkpoint, trustDocument, latestDocument, fileDocument, patchDocument);
    }

    internal async Task<IDisposable> AcquireCommitPermitAsync(VerifiedDistributionRelease release, CancellationToken token)
    {
        FileStream lease = await _cache.AcquireAsync(token).ConfigureAwait(false);
        try
        {
            var current = await _cache.ReadCheckpointAsync(token).ConfigureAwait(false);
            if (current == null || current != release.CommitCheckpoint || release.CommitExpiresAt <= _clock.GetUtcNow())
                throw new InvalidDataException("The prepared release is no longer authorized. Refresh the launcher and try again.");
            token.ThrowIfCancellationRequested();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static VerifiedDistributionRelease AuthorizeCommit(VerifiedDistributionRelease release,
        TrustCheckpoint trusted, SignedDistributionDocument trustDocument, SignedDistributionDocument latest,
        SignedDistributionDocument files, SignedDistributionDocument patches)
    {
        // The metadata and every signature have already passed verification. Keep only the identity and
        // earliest expiration needed to recheck authorization under the cache lock at the transaction boundary.
        var signers = new HashSet<string>(StringComparer.Ordinal)
        {
            DetachedMetadataSignature.ReadKeyId(latest.Signature),
            DetachedMetadataSignature.ReadKeyId(files.Signature),
            DetachedMetadataSignature.ReadKeyId(patches.Signature)
        };
        using var document = JsonDocument.Parse(trustDocument.Payload);
        var trust = document.RootElement;
        DateTimeOffset deadline = release.Publication.Latest.ExpiresAt;
        DateTimeOffset trustExpires = trust.GetProperty("expiresAt").GetDateTimeOffset();
        if (trustExpires < deadline) deadline = trustExpires;
        foreach (var key in trust.GetProperty("keys").EnumerateArray())
        {
            if (!signers.Remove(key.GetProperty("keyId").GetString()!)) continue;
            DateTimeOffset expires = key.GetProperty("validUntil").GetDateTimeOffset();
            if (expires < deadline) deadline = expires;
        }

        if (signers.Count != 0)
            throw new InvalidDataException("The verified release contains an unexpected signing key.");
        return release with
        {
            CommitCheckpoint = new DistributionHighWater(trusted, release.Publication.Checkpoint),
            CommitExpiresAt = deadline
        };
    }

    private ReleaseTrust VerifyTrust(SignedDistributionDocument value, ECDsa root, TrustCheckpoint? previous) =>
        ReleaseTrust.Verify(value.Payload.Span, value.Signature, root, _clock.GetUtcNow(), previous, _minimumTrustRevision);

    private VerifiedPublication VerifyLatest(SignedDistributionDocument value, ReleaseTrust trust, PublicationCheckpoint? previous) =>
        PublicationTrust.VerifyLatest(value.Payload.Span, value.Signature, trust, _clock.GetUtcNow(), previous);

    private VerifiedFileManifest VerifyFiles(SignedDistributionDocument value, VerifiedPublication publication, ReleaseTrust trust) =>
        PublicationTrust.VerifyFiles(value.Payload.Span, value.Signature, publication, trust, _clock.GetUtcNow(), _limits);

    private PatchManifest VerifyPatches(SignedDistributionDocument value, VerifiedPublication publication,
        VerifiedFileManifest files, ReleaseTrust trust) =>
        PublicationTrust.VerifyPatches(value.Payload.Span, value.Signature, publication, files, trust, _clock.GetUtcNow(), _limits);

    private static async Task<SignedDistributionDocument> FetchDocumentAsync(
        Func<Task<SignedDistributionDocument>> request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var document = await request().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return document;
        }
        catch (Exception ex) when (IsTemporarilyUnavailable(ex))
        {
            token.ThrowIfCancellationRequested();
            throw new DistributionMetadataUnavailableException(ex);
        }
    }

    private static bool IsTemporarilyUnavailable(Exception exception) => exception switch
    {
        // The transport wraps its own deadlines as TimeoutException; a caller cancellation remains OperationCanceledException.
        TimeoutException or EndOfStreamException => true,
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or
            HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } => true,
        HttpIOException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded } => true,
        _ => false
    };
}

internal sealed class DistributionMetadataUnavailableException(Exception cause)
    : IOException("Verified Distribution metadata is temporarily unavailable.", cause);
