using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TheSandbox.Plugin.Distribution;

/// <summary>Exact bytes and the detached JWS returned by Distribution. Verify before deserializing.</summary>
internal sealed record SignedDistributionDocument(ReadOnlyMemory<byte> Payload, string Signature);

internal enum DistributionObjectKind
{
    File,
    Patch
}

internal sealed record DistributionHttpOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxAttempts { get; init; } = 3;
    public long MaximumObjectBytes { get; init; } = 4L << 30;
    public long DownloadBytesPerSecond { get; init; }
}

/// <summary>Public Distribution v1 transport. All routes are relative to the configured HTTPS origin.</summary>
internal sealed partial class DistributionHttpTransport : IDisposable
{
    internal const string SignatureHeader = "X-Distribution-Signature";

    private const int BufferSize = 64 * 1024;
    private const int MaximumSmallDocumentBytes = 16 * 1024;
    private const int MaximumFileManifestBytes = 16 * 1024 * 1024;
    private const int MaximumPatchManifestBytes = 64 * 1024 * 1024;
    private const int MaximumSignatureChars = 1024;
    private const int MaxConnections = 4;
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(5);

    private readonly HttpClient _client;
    private readonly DistributionHttpOptions _options;
    private readonly SemaphoreSlim _downloadSlots = new(MaxConnections);
    private readonly SemaphoreSlim _rateGate = new(1);
    private readonly int _readSize;
    private readonly double _creditCapacity;
    private double _downloadCredit;
    private long _creditTimestamp = Stopwatch.GetTimestamp();

    internal DistributionHttpTransport(Uri trustedOrigin, DistributionHttpOptions? options = null)
        : this(trustedOrigin, options, null) { }

    internal DistributionHttpTransport(Uri trustedOrigin, DistributionHttpOptions? options, HttpMessageHandler? testHandler)
    {
        ArgumentNullException.ThrowIfNull(trustedOrigin);
        if (!trustedOrigin.IsAbsoluteUri || trustedOrigin.Scheme != Uri.UriSchemeHttps ||
            trustedOrigin.Host.Length == 0 || trustedOrigin.UserInfo.Length != 0 ||
            trustedOrigin.Query.Length != 0 || trustedOrigin.Fragment.Length != 0)
            throw new ArgumentException("Distribution requires a configured HTTPS origin.", nameof(trustedOrigin));

        _options = options ?? new DistributionHttpOptions();
        if (_options.RequestTimeout <= TimeSpan.Zero || _options.RequestTimeout > TimeSpan.FromMinutes(2) ||
            _options.MaxAttempts is < 1 or > 5 || _options.MaximumObjectBytes <= 0 ||
            _options.DownloadBytesPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(options));

        _readSize = _options.DownloadBytesPerSecond == 0 ? BufferSize :
            (int)Math.Clamp(_options.DownloadBytesPerSecond / 4, 1, BufferSize);
        _creditCapacity = Math.Clamp(_options.DownloadBytesPerSecond / 4, _readSize, 4L * BufferSize);
        HttpMessageHandler handler = testHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            MaxResponseHeadersLength = 16,
            MaxConnectionsPerServer = MaxConnections,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _client = new HttpClient(handler)
        {
            BaseAddress = new Uri(trustedOrigin.GetLeftPart(UriPartial.Authority)),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal Task<SignedDistributionDocument> GetTrustAsync(CancellationToken token) =>
        ReadMetadataAsync("/distribution/v1/trust", MaximumSmallDocumentBytes, null, null, token);

    internal Task<SignedDistributionDocument> GetLatestAsync(CancellationToken token) =>
        ReadMetadataAsync("/distribution/v1/latest", MaximumSmallDocumentBytes, null, null, token);

    internal Task<SignedDistributionDocument> GetFileManifestAsync(Guid releaseId, long signedSize, string sha256,
        CancellationToken token) =>
        ReadMetadataAsync(ReleasePath(releaseId, "manifest"), MaximumFileManifestBytes, signedSize, sha256, token);

    internal Task<SignedDistributionDocument> GetPatchManifestAsync(Guid releaseId, long signedSize, string sha256,
        CancellationToken token) =>
        ReadMetadataAsync(ReleasePath(releaseId, "patches"), MaximumPatchManifestBytes, signedSize, sha256, token);

    private Task<SignedDistributionDocument> ReadMetadataAsync(string path, int maximumBytes, long? signedSize,
        string? sha256, CancellationToken token)
    {
        if (signedSize is <= 0 || signedSize > maximumBytes)
            throw new InvalidDataException("The signed size exceeds the Distribution document limit.");

        byte[]? expectedHash = signedSize.HasValue ? ParseHash(sha256) : null;
        return RetryAsync(async cancellation =>
        {
            using var timeout = NewTimeout(cancellation);
            using var request = CreateRequest(HttpMethod.Get, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using HttpResponseMessage response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
            EnsureStatus(response, HttpStatusCode.OK);
            RequireIdentityEncoding(response);
            MediaTypeHeaderValue? contentType = response.Content.Headers.ContentType;
            if (contentType is null ||
                !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                contentType.CharSet is { } charset &&
                !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Distribution response is not a JSON document.");

            if (!response.Headers.TryGetValues(SignatureHeader, out var signatures))
                throw new InvalidDataException("The Distribution document has no detached signature.");

            using var signatureValues = signatures.GetEnumerator();
            if (!signatureValues.MoveNext() || signatureValues.Current is not { Length: > 0 and <= MaximumSignatureChars } signature ||
                signature.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) ||
                signatureValues.MoveNext())
                throw new InvalidDataException("The Distribution response has an invalid signature header.");

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength is <= 0 || contentLength > maximumBytes ||
                signedSize.HasValue && contentLength.HasValue && signedSize != contentLength)
                throw new InvalidDataException("Distribution metadata has an invalid response size.");

            using Stream input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            int? exactSize = (int?)(signedSize ?? contentLength);
            byte[] payload = await ReadLimitedAsync(input, maximumBytes, exactSize, timeout.Token).ConfigureAwait(false);
            if (expectedHash is not null &&
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), expectedHash))
                throw new InvalidDataException("Distribution metadata does not match the signed SHA-256.");

            return new SignedDistributionDocument(payload, signature);
        }, token);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream input, int maximumBytes, int? exactSize,
        CancellationToken token)
    {
        if (exactSize is { } count)
        {
            var bytes = GC.AllocateUninitializedArray<byte>(count);
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var end = new byte[1];
            if (await input.ReadAsync(end, token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("Distribution metadata is larger than its expected size.");

            return bytes;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var data = new MemoryStream();
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferSize), token).ConfigureAwait(false)) != 0)
            {
                if (read > maximumBytes - data.Length)
                    throw new InvalidDataException("Distribution metadata exceeds its byte limit.");
                data.Write(buffer, 0, read);
            }

            return data.Length > 0 ? data.ToArray() : throw new InvalidDataException("Distribution metadata is empty.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ReleasePath(Guid releaseId, string document)
    {
        if (releaseId == Guid.Empty)
            throw new ArgumentException("The Distribution release ID is empty.", nameof(releaseId));

        return $"/distribution/v1/releases/{releaseId:D}/{document}";
    }

    private static byte[] ParseHash(string? sha256)
    {
        if (sha256 is not { Length: 64 } || sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Distribution object identities are lowercase SHA-256 values.", nameof(sha256));

        return Convert.FromHexString(sha256);
    }

    private CancellationTokenSource NewTimeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_options.RequestTimeout);
        return timeout;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

    private static void RequireIdentityEncoding(HttpResponseMessage response)
    {
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Count != 0 &&
            (encodings.Count != 1 || !encodings.Contains("identity", StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unexpected encoding of Distribution response bytes.");
    }

    private static void EnsureStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
            return;

        if (response.IsSuccessStatusCode)
            throw new InvalidDataException($"Unexpected Distribution HTTP status {(int)response.StatusCode}.");

        throw new DistributionHttpStatusException(response.StatusCode, response.Headers.RetryAfter);
    }

    private async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await action(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                if (attempt >= _options.MaxAttempts)
                    throw new TimeoutException("Distribution did not respond within the configured timeout.", ex);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && attempt < _options.MaxAttempts && IsRetryable(ex))
            {
                if (ex is DistributionHttpStatusException { RetryAfter: { } delay } && delay > TimeSpan.Zero)
                {
                    if (delay > MaximumRetryDelay)
                        throw;

                    await Task.Delay(delay, token).ConfigureAwait(false);
                    continue;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), token).ConfigureAwait(false);
        }
    }

    private static bool IsRetryable(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.ConnectionError or
            HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } => true,
        HttpIOException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded } => true,
        EndOfStreamException => true,
        _ => false
    };

    private sealed class DistributionHttpStatusException(HttpStatusCode status, RetryConditionHeaderValue? retryAfter)
        : HttpRequestException($"Distribution returned HTTP {(int)status}.", null, status)
    {
        internal TimeSpan? RetryAfter { get; } = retryAfter?.Delta ??
            (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
    }

    public void Dispose()
    {
        _client.Dispose();
        _downloadSlots.Dispose();
        _rateGate.Dispose();
    }
}
