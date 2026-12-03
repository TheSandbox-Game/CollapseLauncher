using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;

namespace TheSandbox.Plugin.Distribution;

internal sealed record DistributionHighWater(TrustCheckpoint Trust, PublicationCheckpoint? Publication);

internal sealed record DistributionMetadataSnapshot(SignedDistributionDocument Trust, SignedDistributionDocument Latest,
    SignedDistributionDocument Files, SignedDistributionDocument Patches);

/// <summary>Transactional cache records below a caller-provided private profile directory.</summary>
internal sealed partial class DistributionMetadataCache
{
    private const int CheckpointVersion = 1;
    private const int CheckpointLimit = 4096;
    private const int CheckpointHashBytes = 32;
    private const int CheckpointHeaderBytes = 5 + CheckpointHashBytes;
    private const int TrustLimit = 16 * 1024;
    private const int SignatureLimit = 1024;
    private const int LengthBytes = 8;
    private const int MaximumSnapshotBytes = 5 + 4 * (LengthBytes + SignatureLimit) + TrustLimit +
        LatestPublication.MaxWireBytes + FileManifest.MaxWireBytes + PatchManifest.MaxWireBytes;

    private static readonly CheckpointJson Json = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 5
    });

    private static ReadOnlySpan<byte> CheckpointMagic => "TSDH1"u8;
    private static ReadOnlySpan<byte> SnapshotMagic => "TSDC1"u8;

    private readonly string _directory;
    private readonly string _rootId;
    private readonly string _checkpointPath;
    private readonly string _snapshotPath;
    private readonly string _lockPath;

    internal DistributionMetadataCache(string profileDirectory, string rootId)
    {
        if (!ContentHash.IsValid(rootId))
            throw new ArgumentException("The Distribution root fingerprint is invalid.", nameof(rootId));

        _rootId = rootId;
        _directory = Path.Combine(Path.GetFullPath(profileDirectory), "Distribution", rootId);
        _checkpointPath = Path.Combine(_directory, "high-water.bin");
        _snapshotPath = Path.Combine(_directory, "verified.bin");
        _lockPath = Path.Combine(_directory, "cache.lock");
    }

    internal async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckDirectoryAncestors();
        Directory.CreateDirectory(_directory);
        CheckDirectoryAncestors();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            CheckRegularFile(_lockPath);
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
            }
        }
    }

    internal async Task<DistributionHighWater?> ReadCheckpointAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CheckRegularFile(_checkpointPath))
        {
            if (CheckRegularFile(_snapshotPath))
                throw new InvalidDataException("A verified Distribution snapshot has no durable checkpoint.");
            return null;
        }

        using var stream = OpenRead(_checkpointPath);
        if (stream.Length is <= CheckpointHeaderBytes or > CheckpointLimit)
            throw InvalidCheckpoint();

        byte[] bytes = new byte[CheckpointLimit + 1];
        int length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (length is <= CheckpointHeaderBytes or > CheckpointLimit ||
            !bytes.AsSpan(0, CheckpointMagic.Length).SequenceEqual(CheckpointMagic))
            throw InvalidCheckpoint();

        ReadOnlySpan<byte> payload = bytes.AsSpan(CheckpointHeaderBytes, length - CheckpointHeaderBytes);
        if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(CheckpointMagic.Length, CheckpointHashBytes),
                SHA256.HashData(payload)))
            throw InvalidCheckpoint();

        StoredHighWater? stored;
        try { stored = JsonSerializer.Deserialize(payload, Json.StoredHighWater); }
        catch (JsonException) { throw InvalidCheckpoint(); }

        if (stored is null || stored.Version != CheckpointVersion || stored.RootId != _rootId)
            throw InvalidCheckpoint();

        return ValidateCheckpoint(new DistributionHighWater(stored.Trust, stored.Publication));
    }

    internal Task WriteCheckpointAsync(DistributionHighWater state)
    {
        ValidateCheckpoint(state);
        var stored = new StoredHighWater(CheckpointVersion, _rootId, state.Trust, state.Publication);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(stored, Json.StoredHighWater);
        byte[] bytes = new byte[CheckpointHeaderBytes + payload.Length];
        CheckpointMagic.CopyTo(bytes);
        SHA256.HashData(payload, bytes.AsSpan(CheckpointMagic.Length, CheckpointHashBytes));
        payload.CopyTo(bytes.AsSpan(CheckpointHeaderBytes));
        return AtomicWriteAsync(_checkpointPath, (stream, token) => stream.WriteAsync(bytes, token).AsTask(),
            CancellationToken.None);
    }

    internal async Task<DistributionMetadataSnapshot?> ReadSnapshotAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!CheckRegularFile(_snapshotPath))
            return null;

        using var stream = OpenRead(_snapshotPath);
        if (stream.Length <= SnapshotMagic.Length || stream.Length > MaximumSnapshotBytes)
            throw InvalidSnapshot();

        var magic = new byte[SnapshotMagic.Length];
        await stream.ReadExactlyAsync(magic, token).ConfigureAwait(false);
        if (!magic.AsSpan().SequenceEqual(SnapshotMagic))
            throw InvalidSnapshot();

        var trust = await ReadDocumentAsync(stream, TrustLimit, token).ConfigureAwait(false);
        var latest = await ReadDocumentAsync(stream, LatestPublication.MaxWireBytes, token).ConfigureAwait(false);
        var files = await ReadDocumentAsync(stream, FileManifest.MaxWireBytes, token).ConfigureAwait(false);
        var patches = await ReadDocumentAsync(stream, PatchManifest.MaxWireBytes, token).ConfigureAwait(false);
        if (stream.Position != stream.Length)
            throw InvalidSnapshot();

        return new DistributionMetadataSnapshot(trust, latest, files, patches);
    }

    internal Task WriteSnapshotAsync(DistributionMetadataSnapshot value, CancellationToken token) =>
        AtomicWriteAsync(_snapshotPath, async (stream, cancellation) =>
        {
            await stream.WriteAsync(SnapshotMagic.ToArray(), cancellation).ConfigureAwait(false);
            await WriteDocumentAsync(stream, value.Trust, TrustLimit, cancellation).ConfigureAwait(false);
            await WriteDocumentAsync(stream, value.Latest, LatestPublication.MaxWireBytes, cancellation).ConfigureAwait(false);
            await WriteDocumentAsync(stream, value.Files, FileManifest.MaxWireBytes, cancellation).ConfigureAwait(false);
            await WriteDocumentAsync(stream, value.Patches, PatchManifest.MaxWireBytes, cancellation).ConfigureAwait(false);
        }, token);

    private static async Task<SignedDistributionDocument> ReadDocumentAsync(FileStream stream, int byteLimit, CancellationToken token)
    {
        var header = new byte[LengthBytes];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int payloadBytes = BinaryPrimitives.ReadInt32LittleEndian(header);
        int signatureBytes = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        ValidateDocumentLengths(payloadBytes, signatureBytes, byteLimit);
        if (payloadBytes + signatureBytes > stream.Length - stream.Position)
            throw InvalidSnapshot();

        var payload = GC.AllocateUninitializedArray<byte>(payloadBytes);
        var signature = GC.AllocateUninitializedArray<byte>(signatureBytes);
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(signature, token).ConfigureAwait(false);
        return new SignedDistributionDocument(payload, Encoding.ASCII.GetString(signature));
    }

    private static async Task WriteDocumentAsync(FileStream stream, SignedDistributionDocument value, int byteLimit,
        CancellationToken token)
    {
        ValidateDocumentLengths(value.Payload.Length, value.Signature.Length, byteLimit);
        var header = new byte[LengthBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, value.Payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), value.Signature.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(value.Payload, token).ConfigureAwait(false);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(value.Signature), token).ConfigureAwait(false);
    }

    private static void ValidateDocumentLengths(int payloadBytes, int signatureBytes, int byteLimit)
    {
        if (payloadBytes <= 0 || payloadBytes > byteLimit || signatureBytes is <= 0 or > SignatureLimit)
            throw InvalidSnapshot();
    }

    private static DistributionHighWater ValidateCheckpoint(DistributionHighWater state)
    {
        TrustCheckpoint trust = state.Trust;
        if (trust.Revision <= 0 || trust.PublicationEpoch <= 0 || !ContentHash.IsValid(trust.PayloadHash))
            throw InvalidCheckpoint();

        if (state.Publication is { } latest &&
            (latest.Epoch <= 0 || latest.Epoch > trust.PublicationEpoch || latest.Generation <= 0 ||
             latest.ReleaseId == Guid.Empty || !ContentHash.IsValid(latest.ManifestHash) || !ContentHash.IsValid(latest.PatchesHash) ||
             latest.ManifestSize is <= 0 or > FileManifest.MaxWireBytes || latest.PatchesSize is <= 0 or > PatchManifest.MaxWireBytes ||
             latest.PublishedAt == default || latest.PublishedAt.Offset != TimeSpan.Zero))
            throw InvalidCheckpoint();

        return state;
    }

    private static async Task AtomicWriteAsync(string path, Func<FileStream, CancellationToken, Task> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckRegularFile(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await write(stream, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void CheckDirectoryAncestors()
    {
        for (var directory = new DirectoryInfo(_directory); directory is not null; directory = directory.Parent)
        {
            if (GetAttributes(directory.FullName) is { } attributes &&
                ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0))
                throw new InvalidDataException("The Distribution cache path must contain ordinary directories.");
        }
    }

    private static bool CheckRegularFile(string path)
    {
        if (GetAttributes(path) is not { } attributes)
            return false;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("A Distribution cache record is not a regular file.");

        return true;
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static InvalidDataException InvalidCheckpoint() => new("Invalid durable Distribution checkpoint.");
    private static InvalidDataException InvalidSnapshot() => new("Invalid verified Distribution cache snapshot.");

    internal sealed record StoredHighWater(
        [property: JsonRequired] int Version,
        [property: JsonRequired] string RootId,
        [property: JsonRequired] TrustCheckpoint Trust,
        [property: JsonRequired] PublicationCheckpoint? Publication);

    [JsonSerializable(typeof(StoredHighWater))]
    private sealed partial class CheckpointJson : JsonSerializerContext;
}
