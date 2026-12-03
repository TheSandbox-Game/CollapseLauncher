using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TheSandbox.Distribution.Contracts;
using TheSandbox.Distribution.Contracts.Security;

namespace TheSandbox.Plugin.Installation;

internal sealed record InstalledInstallation(string RootPath, Guid TransactionId, FileManifest Manifest,
    PublicationCheckpoint Publication);

internal sealed record InstallationFileIdentity(long Size, string Sha256)
{
    internal static InstallationFileIdentity From(ManifestFile file) => new(file.Size, file.Sha256);
}

internal sealed record InstallationChange(string Path, InstallationFileIdentity? Original, InstallationFileIdentity? Target);

internal sealed record InstallationJournal(Guid Id, Guid StageId, Guid? PreviousId, string RootPath,
    Guid ReleaseId, IReadOnlyList<InstallationChange> Changes, bool Removing = false);

internal sealed record InstallationReceipt(Guid TransactionId, InstalledInstallation? Installation);

internal sealed partial class InstallationTransactionState
{
    private const int FileLimit = 64 * 1024 * 1024;
    private const int HeaderSize = 5 + 32;
    private static ReadOnlySpan<byte> JournalMagic => "TSIJ1"u8;
    private static ReadOnlySpan<byte> ReceiptMagic => "TSIR1"u8;
    private static readonly StateJson Json = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 10
    });

    internal InstallationTransactionState(string workspace, string root)
    {
        Root = root;
        Workspace = workspace;
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        DirectoryPath = ManagedInstallationPath.ValidateRoot(Path.Combine(workspace, "transactions", key));
    }

    internal string Root { get; }
    internal string Workspace { get; }
    internal string DirectoryPath { get; }

    internal string Backup(Guid id, int index) => ManagedInstallationPath.ResolveFile(BackupDirectory(id), $"{index:D5}.bin");

    internal string BackupDirectory(Guid id)
    {
        string path = ManagedInstallationPath.ValidateRoot(Path.Combine(DirectoryPath, $"rollback-{id:N}"));
        InstallationWorkspaceSecurity.RequireDirectoryIfPresent(path);
        return path;
    }

    internal string Operation(Guid id)
    {
        string parent = Path.Combine(Workspace, "operations");
        string path = ManagedInstallationPath.ValidateRoot(Path.Combine(parent, id.ToString("N")));
        InstallationWorkspaceSecurity.RequireDirectoryIfPresent(parent);
        InstallationWorkspaceSecurity.RequireDirectoryIfPresent(path);
        return path;
    }

    internal string Staged(Guid operation, string path)
    {
        string root = Path.Combine(Operation(operation), "files");
        string file = ManagedInstallationPath.ResolveFile(root, path);
        for (string? parent = Path.GetDirectoryName(file); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            InstallationWorkspaceSecurity.RequireDirectoryIfPresent(parent);
            if (parent.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        InstallationWorkspaceSecurity.RequireFileIfPresent(file);
        return file;
    }

    internal bool HasTransactionDirectory() => InstallationWorkspaceSecurity.Exists(DirectoryPath);

    internal void ValidateReceiptAccess() => InstallationWorkspaceSecurity.RequireFileIfPresent(
        ManagedInstallationPath.ResolveFile(DirectoryPath, "installed.bin"));

    internal async Task<IDisposable> AcquireAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = InstallationWorkspaceSecurity.Open(Workspace, DirectoryPath);
        try
        {
            string path = ManagedInstallationPath.ResolveFile(DirectoryPath, "apply.lock");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    InstallationWorkspaceSecurity.RequireFileIfPresent(path);
                    return new WorkspaceLock(InstallationWorkspaceSecurity.OpenPrivateFile(path, FileMode.OpenOrCreate,
                        4096, FileOptions.None), scope);
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal async Task<InstallationReceipt?> ReadReceiptAsync(CancellationToken token)
    {
        var stored = await ReadAsync("installed.bin", ReceiptMagic.ToArray(), Json.StoredReceipt, token).ConfigureAwait(false);
        if (stored is null) return null;
        CheckRoot(stored.RootPath);
        if (stored.TransactionId == Guid.Empty)
            throw InvalidState();
        if (stored.Manifest is null && stored.Publication is null)
            return new InstallationReceipt(stored.TransactionId, null);
        if (stored.Manifest is null || stored.Publication is not { } publication)
            throw InvalidState();
        var manifest = DistributionJson.ReadFileManifest(stored.Manifest);
        ValidatePublication(publication, manifest);
        return new InstallationReceipt(stored.TransactionId, new InstalledInstallation(Root, stored.TransactionId, manifest, publication));
    }

    internal Task WriteInstalledAsync(InstalledInstallation installation)
    {
        CheckRoot(installation.RootPath);
        ValidatePublication(installation.Publication, installation.Manifest);
        return WriteAsync("installed.bin", ReceiptMagic.ToArray(), new StoredReceipt(installation.TransactionId,
            installation.RootPath, installation.Publication, DistributionJson.WriteFileManifest(installation.Manifest)), Json.StoredReceipt);
    }

    internal Task WriteRemovedAsync(Guid transactionId) => WriteAsync("installed.bin", ReceiptMagic.ToArray(),
        new StoredReceipt(transactionId, Root, null, null), Json.StoredReceipt);

    internal async Task<InstallationJournal?> ReadJournalAsync(CancellationToken token)
    {
        var journal = await ReadAsync("active.bin", JournalMagic.ToArray(), Json.InstallationJournal, token).ConfigureAwait(false);
        if (journal is not null) ValidateJournal(journal);
        return journal;
    }

    internal Task WriteJournalAsync(InstallationJournal journal)
    {
        ValidateJournal(journal);
        return WriteAsync("active.bin", JournalMagic.ToArray(), journal, Json.InstallationJournal);
    }

    internal void ClearJournal() => File.Delete(ManagedInstallationPath.ResolveFile(DirectoryPath, "active.bin"));

    private async Task<T?> ReadAsync<T>(string name, byte[] magic, JsonTypeInfo<T> type, CancellationToken token) where T : class
    {
        string path = ManagedInstallationPath.ResolveFile(DirectoryPath, name);
        InstallationWorkspaceSecurity.RequireFileIfPresent(path);
        using FileStream? stream = ManagedInstallationPath.OpenForVerification(path);
        if (stream is null) return null;
        if (stream.Length is <= HeaderSize or > FileLimit) throw InvalidState();

        byte[] buffer = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
        if (!buffer.AsSpan(0, magic.Length).SequenceEqual(magic) ||
            !CryptographicOperations.FixedTimeEquals(buffer.AsSpan(magic.Length, 32), SHA256.HashData(buffer.AsSpan(HeaderSize))))
            throw InvalidState();

        try { return JsonSerializer.Deserialize(buffer.AsSpan(HeaderSize), type) ?? throw InvalidState(); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid installation transaction state.", ex); }
    }

    private async Task WriteAsync<T>(string name, byte[] magic, T document, JsonTypeInfo<T> type)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(document, type);
        if (payload.Length > FileLimit - HeaderSize) throw InvalidState();
        byte[] header = new byte[HeaderSize];
        magic.CopyTo(header, 0);
        SHA256.HashData(payload, header.AsSpan(magic.Length));

        string path = ManagedInstallationPath.ResolveFile(DirectoryPath, name);
        InstallationWorkspaceSecurity.RequireFileIfPresent(path);
        string temporary = ManagedInstallationPath.ResolveFile(DirectoryPath, $"state-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var stream = InstallationWorkspaceSecurity.OpenPrivateFile(temporary, FileMode.CreateNew,
                       64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await stream.WriteAsync(header).ConfigureAwait(false);
                await stream.WriteAsync(payload).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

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

    private void CheckRoot(string root)
    {
        if (!string.Equals(root, Root, StringComparison.OrdinalIgnoreCase)) throw InvalidState();
    }

    private static void ValidatePublication(PublicationCheckpoint publication, FileManifest manifest)
    {
        if (publication.ReleaseId != manifest.Release.ReleaseId || publication.Epoch <= 0 || publication.Generation <= 0 ||
            !ContentHash.IsValid(publication.ManifestHash) || !ContentHash.IsValid(publication.PatchesHash) ||
            publication.ManifestSize is <= 0 or > FileManifest.MaxWireBytes || publication.PatchesSize is <= 0 or > PatchManifest.MaxWireBytes ||
            publication.PublishedAt == default || publication.PublishedAt.Offset != TimeSpan.Zero)
            throw InvalidState();
    }

    private void ValidateJournal(InstallationJournal journal)
    {
        CheckRoot(journal.RootPath);
        if (journal.Id == Guid.Empty || journal.Removing != (journal.StageId == Guid.Empty) || journal.ReleaseId == Guid.Empty ||
            journal.PreviousId == Guid.Empty || journal.PreviousId == journal.Id || journal.Changes is null ||
            journal.Changes.Count > 2 * ManifestLimits.Default.MaxFiles || journal.Removing && journal.PreviousId is null)
            throw InvalidState();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in journal.Changes)
        {
            if (change is null || change.Original is null && change.Target is null || !paths.Add(change.Path) ||
                journal.Removing && change.Target is not null)
                throw InvalidState();
            ManagedPath.Validate(change.Path);
            ValidateIdentity(change.Original);
            ValidateIdentity(change.Target);
        }
    }

    private static void ValidateIdentity(InstallationFileIdentity? identity)
    {
        if (identity is not null && (identity.Size < 0 || identity.Size > ManifestLimits.Default.MaxFileBytes ||
            !ContentHash.IsValid(identity.Sha256))) throw InvalidState();
    }

    private static InvalidDataException InvalidState() => new("Invalid installation transaction state.");

    private sealed class WorkspaceLock(FileStream stream, InstallationWorkspaceSecurity scope) : IDisposable
    {
        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { scope.Dispose(); }
        }
    }

    internal sealed record StoredReceipt([property: JsonRequired] Guid TransactionId, [property: JsonRequired] string RootPath,
        [property: JsonRequired] PublicationCheckpoint? Publication, [property: JsonRequired] byte[]? Manifest);

    [JsonSerializable(typeof(StoredReceipt))]
    [JsonSerializable(typeof(InstallationJournal))]
    private sealed partial class StateJson : JsonSerializerContext;
}
