using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal sealed record TheSandboxLauncherUpdateOffer(TheSandboxLauncherUpdateManifest Manifest, byte[] Payload, byte[] Signature);

internal sealed class TheSandboxLauncherUpdateSource : IDisposable
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(20);
    private readonly TheSandboxLauncherUpdateSettings _settings;
    private readonly HttpClient _http;

    internal TheSandboxLauncherUpdateSource(TheSandboxLauncherUpdateSettings settings) : this(settings, new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None
    }) { }

    internal TheSandboxLauncherUpdateSource(TheSandboxLauncherUpdateSettings settings, HttpMessageHandler handler)
    {
        _settings = settings;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<TheSandboxLauncherUpdateOffer?> CheckAsync(DateTimeOffset now, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(MetadataTimeout);
        byte[]? json = await ReadSmallAsync("latest.json", TheSandboxLauncherUpdateManifest.MaximumManifestBytes, timeout.Token)
            .ConfigureAwait(false);
        if (json == null) return null;
        byte[]? signature = await ReadSmallAsync("latest.sig", 92, timeout.Token).ConfigureAwait(false);
        if (signature == null) throw new InvalidDataException("The launcher release is missing its detached signature.");
        return new TheSandboxLauncherUpdateOffer(TheSandboxLauncherUpdateManifest.Verify(json, signature, _settings.PinnedSpki, now),
            json, signature);
    }

    internal async Task DownloadAsync(TheSandboxLauncherUpdateManifest release, Stream output, Action<int> progress,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadIdleTimeout);
        if (release.FileName != TheSandboxLauncherUpdateManifest.GetPackageName(release.Version.ToString(3)))
            throw new InvalidDataException("Invalid launcher package name.");
        using var response = await GetAsync(release.FileName, timeout.Token).ConfigureAwait(false);
        RequireContent(response, release.Size, exactLength: true);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await CopyVerifiedAsync(input, output, release, progress, timeout, token).ConfigureAwait(false);
    }

    internal static async Task VerifyPackageAsync(Stream package, TheSandboxLauncherUpdateManifest release,
        CancellationToken token)
    {
        if (!package.CanSeek || package.Length != release.Size)
            throw new InvalidDataException("The local launcher package has a different size from its signed release.");
        package.Position = 0;
        byte[] hash = await SHA256.HashDataAsync(package, token).ConfigureAwait(false);
        if (Convert.ToHexStringLower(hash) != release.Sha256)
            throw new InvalidDataException("The local launcher package has a different SHA-256 from its signed release.");
        package.Position = 0;
    }

    private static async Task CopyVerifiedAsync(Stream input, Stream output, TheSandboxLauncherUpdateManifest release,
        Action<int> report, CancellationTokenSource timeout, CancellationToken caller)
    {
        if (release.Size is <= 0 or > TheSandboxLauncherUpdateManifest.MaximumPackageBytes)
            throw new InvalidDataException("The signed package size is outside the launcher update limit.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long total = 0;
            int previousProgress = 0;
            report(previousProgress);
            while (total < release.Size)
            {
                timeout.CancelAfter(DownloadIdleTimeout);
                int received = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(release.Size - total, buffer.Length)),
                    timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (received == 0) throw new EndOfStreamException("The launcher update download ended prematurely.");
                digest.AppendData(buffer, 0, received);
                await output.WriteAsync(buffer.AsMemory(0, received), caller).ConfigureAwait(false);
                total += received;
                int progress = (int)(total * 99 / release.Size);
                if (progress != previousProgress) report(previousProgress = progress);
            }
            timeout.CancelAfter(DownloadIdleTimeout);
            if (await input.ReadAsync(buffer.AsMemory(0, 1), timeout.Token).ConfigureAwait(false) != 0
                || Convert.ToHexStringLower(digest.GetHashAndReset()) != release.Sha256)
                throw new InvalidDataException("The launcher package digest or length is invalid.");
            await output.FlushAsync(caller).ConfigureAwait(false);
            report(100);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<byte[]?> ReadSmallAsync(string name, int maximum, CancellationToken token)
    {
        using var response = await GetAsync(name, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        RequireContent(response, maximum);
        await using var content = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[maximum + 1];
        int read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (read is 0 || read > maximum) throw new InvalidDataException("Launcher update metadata exceeds its size limit.");
        return buffer.AsSpan(0, read).ToArray();
    }

    private async Task<HttpResponseMessage> GetAsync(string file, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_settings.Feed, file));
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private static void RequireContent(HttpResponseMessage response, long maximum, bool exactLength = false)
    {
        long? length = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0
            || length > maximum || exactLength && length != null && length != maximum)
            throw new InvalidDataException("The launcher update source returned an invalid response.");
    }

    public void Dispose() => _http.Dispose();
}
