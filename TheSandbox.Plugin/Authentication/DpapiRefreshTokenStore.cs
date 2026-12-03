using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

#nullable enable
namespace TheSandbox.Plugin.Authentication;

internal sealed record SavedLauncherRefresh(Guid AccountId, Guid SessionId, DateTimeOffset ExpiresAt, string RefreshToken)
{
    internal static SavedLauncherRefresh FromSession(LauncherSessionTokens tokens) =>
        new(tokens.AccountId, tokens.SessionId, tokens.RefreshExpiresAt, tokens.RefreshToken);

    public override string ToString() => nameof(SavedLauncherRefresh);
}

/// <summary>One writer per launcher profile and authentication origin. Hold the lease for the client's lifetime.</summary>
internal sealed class DpapiRefreshTokenStore : IDisposable
{
    private const byte Version = 1;
    private const int AccountOffset = 1;
    private const int SessionOffset = AccountOffset + 16;
    private const int ExpiryOffset = SessionOffset + 16;
    private const int TokenOffset = ExpiryOffset + sizeof(long);
    private const int PlaintextBytes = TokenOffset + AuthWire.SessionTokenLength;
    private const int BlobLimit = 4096;

    private readonly string _file;
    private readonly byte[] _entropy;
    private readonly FileStream _lease;

    private DpapiRefreshTokenStore(Uri origin, string file, byte[] entropy, FileStream lease)
    {
        Origin = origin;
        _file = file;
        _entropy = entropy;
        _lease = lease;
    }

    internal Uri Origin { get; }

    internal static DpapiRefreshTokenStore? TryOpen(string profileDirectory, Uri authAddress)
    {
        Uri origin = AuthWire.NormalizeOrigin(authAddress);
        if (!OperatingSystem.IsWindows())
            return null;

        string directory = Path.Combine(Path.GetFullPath(profileDirectory), "Authentication");
        string identity = "TheSandbox.Launcher.AuthRefresh.v1\0" + origin.AbsoluteUri;
        byte[] entropy = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        string file = Path.Combine(directory, Convert.ToHexStringLower(entropy));
        try
        {
            Directory.CreateDirectory(directory);
            RequireRegularFile(file + ".lock");
            var lease = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new DpapiRefreshTokenStore(origin, file + ".dpapi", entropy, lease);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal SavedLauncherRefresh? Read()
    {
        RequireLease();
        try
        {
            RequireRegularFile(_file);
            using var stream = File.OpenRead(_file);
            if (stream.Length is <= 0 or > BlobLimit)
                throw InvalidBlob();

            byte[] encrypted = new byte[BlobLimit + 1];
            int read = stream.ReadAtLeast(encrypted, encrypted.Length, throwOnEndOfStream: false);
            if (read is 0 or > BlobLimit)
                throw InvalidBlob();

            byte[] plain = WindowsUserDpapi.Transform(encrypted.AsSpan(0, read), _entropy, protect: false, PlaintextBytes);
            try
            {
                if (plain.Length != PlaintextBytes || plain[0] != Version)
                    throw InvalidBlob();

                var accountId = new Guid(plain.AsSpan(AccountOffset, 16));
                var sessionId = new Guid(plain.AsSpan(SessionOffset, 16));
                long expiry = BinaryPrimitives.ReadInt64LittleEndian(plain.AsSpan(ExpiryOffset, sizeof(long)));
                string token = Encoding.ASCII.GetString(plain.AsSpan(TokenOffset));
                if (accountId == Guid.Empty || sessionId == Guid.Empty ||
                    expiry <= 0 || expiry > DateTimeOffset.MaxValue.ToUnixTimeSeconds() || !AuthWire.IsToken(token, "r_"))
                    throw InvalidBlob();

                return new SavedLauncherRefresh(accountId, sessionId, DateTimeOffset.FromUnixTimeSeconds(expiry), token);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void Write(SavedLauncherRefresh? saved)
    {
        RequireLease();
        RequireRegularFile(_file);
        if (saved is null)
        {
            File.Delete(_file);
            return;
        }

        if (saved.AccountId == Guid.Empty || saved.SessionId == Guid.Empty ||
            !AuthWire.IsToken(saved.RefreshToken, "r_") || saved.ExpiresAt <= DateTimeOffset.UnixEpoch)
            throw InvalidBlob();

        Span<byte> plain = stackalloc byte[PlaintextBytes];
        byte[] encrypted;
        try
        {
            plain[0] = Version;
            saved.AccountId.TryWriteBytes(plain.Slice(AccountOffset, 16));
            saved.SessionId.TryWriteBytes(plain.Slice(SessionOffset, 16));
            BinaryPrimitives.WriteInt64LittleEndian(plain.Slice(ExpiryOffset, sizeof(long)), saved.ExpiresAt.ToUnixTimeSeconds());
            Encoding.ASCII.GetBytes(saved.RefreshToken, plain[TokenOffset..]);
            encrypted = WindowsUserDpapi.Transform(plain, _entropy, protect: true, BlobLimit);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _file, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private static void RequireRegularFile(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The launcher credential file is not a regular file.");
        }
        catch (FileNotFoundException)
        {
            // The token file or profile lease may not have been created yet.
        }
    }

    private void RequireLease() => ObjectDisposedException.ThrowIf(_lease.SafeFileHandle.IsClosed, this);

    private static InvalidDataException InvalidBlob() => new("Invalid launcher credential data.");

    public void Dispose() => _lease.Dispose();
}

internal static partial class WindowsUserDpapi
{
    private const uint UiForbidden = 1;

    internal static unsafe byte[] Transform(ReadOnlySpan<byte> input, ReadOnlySpan<byte> entropy, bool protect,
        int maximumOutputBytes)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Launcher credentials require Windows DPAPI.");

        fixed (byte* inputBytes = input)
        fixed (byte* entropyBytes = entropy)
        {
            var data = new Blob(input.Length, inputBytes);
            var salt = new Blob(entropy.Length, entropyBytes);
            Blob output = default;
            try
            {
                int ok = protect
                    ? CryptProtectData(&data, null, &salt, 0, 0, UiForbidden, &output)
                    : CryptUnprotectData(&data, 0, &salt, 0, 0, UiForbidden, &output);
                if (ok == 0 || output.Bytes == null || output.Length <= 0 || output.Length > maximumOutputBytes)
                    throw new CryptographicException("Windows could not protect or read launcher credentials.");

                return new ReadOnlySpan<byte>(output.Bytes, output.Length).ToArray();
            }
            finally
            {
                if (output.Bytes != null)
                {
                    if (!protect && output.Length > 0)
                        CryptographicOperations.ZeroMemory(new Span<byte>(output.Bytes, output.Length));
                    LocalFree((nint)output.Bytes);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Blob(int length, byte* bytes)
    {
        internal int Length = length;
        internal byte* Bytes = bytes;
    }

    [LibraryImport("crypt32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CryptProtectData(Blob* input, char* description, Blob* entropy, nint reserved,
        nint prompt, uint flags, Blob* output);

    [LibraryImport("crypt32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CryptUnprotectData(Blob* input, nint description, Blob* entropy, nint reserved,
        nint prompt, uint flags, Blob* output);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LocalFree(nint allocation);
}
