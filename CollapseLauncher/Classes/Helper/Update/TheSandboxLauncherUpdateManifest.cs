using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal sealed record TheSandboxLauncherUpdateManifest(Version Version, string FileName, long Size, string Sha256,
    DateTimeOffset PublishedAt, DateTimeOffset ExpiresAt, string Notes)
{
#if THESANDBOX_ACCEPTANCE_FIXTURE
    internal const string PackageId = "TheSandbox.Launcher.Acceptance";
#else
    internal const string PackageId = "TheSandbox.Launcher";
#endif
    internal const string Channel = "thesandbox-stable";
    internal const string Platform = "win-x64";
    internal const int MaximumManifestBytes = 32 * 1024;
    internal const long MaximumPackageBytes = 1024L * 1024 * 1024;
    private const int MaximumNotesBytes = 16 * 1024;

    internal static TheSandboxLauncherUpdateManifest Verify(byte[] payload, byte[] signatureText, byte[] pinnedSpki,
        DateTimeOffset now)
    {
        if (payload.Length is 0 or > MaximumManifestBytes || signatureText.Length is < 88 or > 92)
            throw new InvalidDataException("Invalid signed launcher release dimensions.");

        string encodedSignature = Encoding.ASCII.GetString(signatureText).TrimEnd('\r', '\n');
        byte[] signature;
        try { signature = Convert.FromBase64String(encodedSignature); }
        catch (FormatException error) { throw new InvalidDataException("Invalid launcher release signature encoding.", error); }
        using var verifier = OpenPublicKey(pinnedSpki);
        ReadOnlySpan<byte> prefix = "TheSandbox.Launcher.Update.v1\n"u8;
        byte[] signedMessage = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(signedMessage);
        payload.CopyTo(signedMessage.AsSpan(prefix.Length));
        if (signature.Length != 64 || Convert.ToBase64String(signature) != encodedSignature || !verifier.VerifyData(signedMessage,
                signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("The launcher release signature does not match the pinned key.");

        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid launcher release metadata.");
        var properties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!properties.Add(property.Name)) throw new InvalidDataException("Duplicate launcher release metadata property.");

        if (ReadNumber(root, "schemaVersion") != 1 || ReadText(root, "packageId") != PackageId
            || ReadText(root, "channel") != Channel || ReadText(root, "platform") != Platform)
            throw new InvalidDataException("The release targets a different launcher product or channel.");
        string textVersion = ReadText(root, "version");
        string file = ReadText(root, "fileName");
        string hash = ReadText(root, "sha256");
        string notes = ReadText(root, "notes");
        long length = ReadNumber(root, "size");
        if (textVersion.Length > 30 || !System.Version.TryParse(textVersion, out var version) || version.Build < 0
            || version.Revision >= 0 || version.ToString(3) != textVersion || file != GetPackageName(textVersion)
            || !IsSha256(hash) || length is <= 0 or > MaximumPackageBytes || Encoding.UTF8.GetByteCount(notes) > MaximumNotesBytes)
            throw new InvalidDataException("Invalid launcher package identity or size.");

        var publishedAt = ReadDate(root, "publishedAt");
        var expiresAt = ReadDate(root, "expiresAt");
        var manifest = new TheSandboxLauncherUpdateManifest(version, file, length, hash, publishedAt, expiresAt, notes);
        manifest.RequireFresh(now);
        return manifest;
    }

    internal void RequireFresh(DateTimeOffset now)
    {
        if (ExpiresAt <= now || ExpiresAt <= PublishedAt || PublishedAt - now > TimeSpan.FromMinutes(5)
            || ExpiresAt - PublishedAt > TimeSpan.FromDays(90))
            throw new InvalidDataException("The signed launcher release is expired or has an invalid publication window.");
    }

    internal static string GetPackageName(string version) => $"{PackageId}-{version}-{Channel}-full.nupkg";

    internal static ECDsa OpenPublicKey(byte[] spki)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new CryptographicException("The launcher update key must be a P-256 SPKI.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static bool IsSha256(string hash)
    {
        if (hash.Length != 64) return false;
        foreach (char character in hash)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    private static string ReadText(JsonElement root, string name) =>
        root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()!
            : throw new InvalidDataException("A required launcher release field is missing.");

    private static long ReadNumber(JsonElement root, string name) => root.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out long value) ? value
            : throw new InvalidDataException("A required launcher release number is invalid.");

    private static DateTimeOffset ReadDate(JsonElement root, string name)
    {
        long seconds = ReadNumber(root, name);
        if (seconds < 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw new InvalidDataException("A launcher release timestamp is out of range.");
        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }
}

internal sealed record TheSandboxLauncherUpdateSettings(Uri Feed, byte[] PinnedSpki)
{
    internal const string FeedProperty = "TheSandboxLauncherUpdateFeed";
    internal const string KeyProperty = "TheSandboxLauncherUpdatePublicKey";

    internal static TheSandboxLauncherUpdateSettings? ReadEmbedded(Assembly assembly)
    {
        string? feed = null;
        string? key = null;
        foreach (var item in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            switch (item.Key)
            {
                case FeedProperty when feed == null: feed = item.Value ?? ""; break;
                case KeyProperty when key == null: key = item.Value ?? ""; break;
                case FeedProperty or KeyProperty: return null;
            }
        }
        return Create(feed, key);
    }

    internal static TheSandboxLauncherUpdateSettings? Create(string? feed, string? key)
    {
        if (feed is not { Length: > 0 and <= 2048 } || key is not { Length: > 0 and <= 256 }
            || !Uri.IsWellFormedUriString(feed, UriKind.Absolute) || !Uri.TryCreate(feed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 || uri.AbsolutePath == "/"
            || !uri.AbsolutePath.EndsWith('/') || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || uri.GetComponents(UriComponents.UserInfo | UriComponents.KeepDelimiter, UriFormat.UriEscaped).Length != 0)
            return null;
        var publicKey = ReadKey(key);
        return publicKey == null ? null : new TheSandboxLauncherUpdateSettings(uri, publicKey);
    }

    internal static byte[]? ReadPinnedKey(Assembly assembly)
    {
        string? value = null;
        foreach (var attribute in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attribute.Key != KeyProperty) continue;
            if (value != null) return null;
            value = attribute.Value ?? "";
        }
        return ReadKey(value);
    }

    private static byte[]? ReadKey(string? key)
    {
        if (key is not { Length: > 0 and <= 256 }) return null;
        try
        {
            byte[] publicKey = Convert.FromBase64String(key);
            if (Convert.ToBase64String(publicKey) != key) return null;
            using var _ = TheSandboxLauncherUpdateManifest.OpenPublicKey(publicKey);
            return publicKey;
        }
        catch (Exception error) when (error is FormatException or CryptographicException) { return null; }
    }
}
