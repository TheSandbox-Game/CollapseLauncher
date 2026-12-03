using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TheSandbox.Plugin.Distribution;

internal sealed partial class DistributionHttpTransport
{
    internal Task<long> GetObjectSizeAsync(DistributionObjectKind kind, string sha256, CancellationToken token)
    {
        _ = ParseHash(sha256);
        string route = ObjectPath(kind, sha256);
        return RetryAsync(async cancellation =>
        {
            using var timeout = NewTimeout(cancellation);
            using var request = CreateRequest(HttpMethod.Head, route);
            using HttpResponseMessage response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
            EnsureStatus(response, HttpStatusCode.OK);
            RequireObjectIdentity(response, sha256);
            return response.Content.Headers.ContentLength is { } length && length >= 0 &&
                   length <= _options.MaximumObjectBytes && response.Content.Headers.ContentRange is null
                ? length
                : throw new InvalidDataException("The Distribution object length is missing or out of bounds.");
        }, token);
    }

    /// <summary>
    /// Downloads to a caller-owned, exclusive scratch stream. Its current length is the
    /// resumable offset. Content is usable only after the method returns successfully.
    /// </summary>
    internal async Task DownloadObjectAsync(DistributionObjectKind kind, string sha256, long signedSize,
        Stream scratch, CancellationToken token, IProgress<long>? received = null)
    {
        ArgumentNullException.ThrowIfNull(scratch);
        byte[] expectedHash = ParseHash(sha256);
        string route = ObjectPath(kind, sha256);
        if (signedSize < 0 || signedSize > _options.MaximumObjectBytes)
            throw new ArgumentOutOfRangeException(nameof(signedSize));
        if (!scratch.CanSeek || !scratch.CanWrite || !scratch.CanRead)
            throw new ArgumentException("Distribution needs a seekable read/write scratch stream.", nameof(scratch));

        await _downloadSlots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (scratch.Length > signedSize)
                scratch.SetLength(0);

            bool hadPartialContent = scratch.Length > 0;
            if (scratch.Length == signedSize)
            {
                if (await HasExpectedHashAsync(scratch, expectedHash, token).ConfigureAwait(false))
                {
                    received?.Report(signedSize);
                    return;
                }
                scratch.SetLength(0);
                if (signedSize == 0)
                    throw new InvalidDataException("The empty Distribution object has an invalid SHA-256.");
            }

            await TransferAsync(route, sha256, signedSize, scratch, received, token).ConfigureAwait(false);
            if (await HasExpectedHashAsync(scratch, expectedHash, token).ConfigureAwait(false))
                return;

            scratch.SetLength(0);
            if (hadPartialContent)
            {
                // A resumable prefix may have been damaged on disk. Try a complete object once.
                await TransferAsync(route, sha256, signedSize, scratch, received, token).ConfigureAwait(false);
                if (await HasExpectedHashAsync(scratch, expectedHash, token).ConfigureAwait(false))
                    return;

                scratch.SetLength(0);
            }

            throw new InvalidDataException("The downloaded Distribution object does not match its SHA-256.");
        }
        finally
        {
            _downloadSlots.Release();
        }
    }

    private Task TransferAsync(string route, string sha256, long size, Stream scratch,
        IProgress<long>? received, CancellationToken token) => RetryAsync(async cancellation =>
    {
        long offset = scratch.Length;
        using var timeout = NewTimeout(cancellation);
        using var request = CreateRequest(HttpMethod.Get, route);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, size - 1);
            request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(QuotedObjectTag(sha256)));
        }

        using HttpResponseMessage response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        EnsureStatus(response, response.StatusCode == HttpStatusCode.PartialContent && offset > 0
            ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
        RequireObjectIdentity(response, sha256);

        ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (range is null || range.Unit != "bytes" || range.From != offset || range.To != size - 1 || range.Length != size ||
                response.Content.Headers.ContentLength != size - offset)
                throw new InvalidDataException("Distribution returned a different byte range than requested.");
        }
        else
        {
            if (range is not null || response.Content.Headers.ContentLength != size)
                throw new InvalidDataException("Distribution returned a different object length than requested.");

            // If-Range can be answered with a complete representation. Replace the prefix.
            if (offset > 0)
            {
                scratch.SetLength(0);
                offset = 0;
            }
        }

        scratch.Position = offset;
        using Stream source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_readSize);
        try
        {
            long remaining = size - offset;
            while (remaining > 0)
            {
                timeout.CancelAfter(_options.RequestTimeout);
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(_readSize, remaining)), timeout.Token)
                    .ConfigureAwait(false);
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0)
                    throw new EndOfStreamException("Distribution ended the object response before its stated length.");

                await LimitSpeedAsync(read, cancellation).ConfigureAwait(false);
                await scratch.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                remaining -= read;
                received?.Report(size - remaining);
            }

            // The object has the exact length on disk. A failure during this EOF check
            // must not turn a retry into a range starting at the end of the object.
            try
            {
                timeout.CancelAfter(_options.RequestTimeout);
                if (await source.ReadAsync(buffer.AsMemory(0, 1), timeout.Token).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("Distribution returned excess object bytes.");
            }
            catch
            {
                scratch.SetLength(offset);
                throw;
            }

            await scratch.FlushAsync(cancellation).ConfigureAwait(false);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }, token);

    private async ValueTask LimitSpeedAsync(int count, CancellationToken token)
    {
        if (_options.DownloadBytesPerSecond == 0)
            return;

        await _rateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            long now = Stopwatch.GetTimestamp();
            double rate = _options.DownloadBytesPerSecond;
            double credit = Math.Min(_creditCapacity,
                _downloadCredit + Stopwatch.GetElapsedTime(_creditTimestamp, now).TotalSeconds * rate);
            if (credit < count)
            {
                double milliseconds = Math.Ceiling(1000 * (count - credit) / rate);
                await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), token).ConfigureAwait(false);
                long afterDelay = Stopwatch.GetTimestamp();
                credit = Math.Min(_creditCapacity, credit + Stopwatch.GetElapsedTime(now, afterDelay).TotalSeconds * rate);
                now = afterDelay;
            }

            _downloadCredit = credit - count;
            _creditTimestamp = now;
        }
        finally
        {
            _rateGate.Release();
        }
    }

    private static async Task<bool> HasExpectedHashAsync(Stream scratch, byte[] expected, CancellationToken token)
    {
        scratch.Position = 0;
        byte[] actual = await SHA256.HashDataAsync(scratch, token).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string ObjectPath(DistributionObjectKind kind, string sha256) => kind switch
    {
        DistributionObjectKind.File => "/distribution/v1/objects/" + sha256,
        DistributionObjectKind.Patch => "/distribution/v1/patch-objects/" + sha256,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string QuotedObjectTag(string sha256) => $"\"{sha256}\"";

    private static void RequireObjectIdentity(HttpResponseMessage response, string sha256)
    {
        RequireIdentityEncoding(response);
        EntityTagHeaderValue? tag = response.Headers.ETag;
        if (tag is null || tag.IsWeak || !string.Equals(tag.Tag, QuotedObjectTag(sha256), StringComparison.Ordinal))
            throw new InvalidDataException("Distribution returned a missing or mismatched strong object ETag.");
    }
}
