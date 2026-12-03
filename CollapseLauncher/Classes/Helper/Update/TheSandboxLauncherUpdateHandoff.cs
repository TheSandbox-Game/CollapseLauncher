using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace CollapseLauncher.Helper.Update;

internal static class TheSandboxLauncherUpdateHandoff
{
    internal const string WorkerName = "TheSandbox.Launcher.UpdateWorker.exe";
    internal const byte Ready = 1;
    internal const byte Commit = 2;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const int HeaderSize = 10;

    internal static async Task SendAsync(Stream pipe, TheSandboxLauncherUpdateOffer offer, CancellationToken token)
    {
        CheckLengths(offer.Payload.Length, offer.Signature.Length);
        byte[] header = new byte[HeaderSize];
        "TSUW"u8.CopyTo(header);
        header[4] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)offer.Payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)offer.Signature.Length);
        await pipe.WriteAsync(header, token).ConfigureAwait(false);
        await pipe.WriteAsync(offer.Payload, token).ConfigureAwait(false);
        await pipe.WriteAsync(offer.Signature, token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<TheSandboxLauncherUpdateManifest> ReadAsync(Stream pipe, byte[] pinnedSpki,
        DateTimeOffset now, CancellationToken token)
    {
        byte[] header = new byte[HeaderSize];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("TSUW"u8) || header[4] != 1 || header[5] != 0)
            throw new InvalidDataException("Invalid launcher update worker handoff.");
        int payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        int signatureLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
        CheckLengths(payloadLength, signatureLength);
        var payload = new byte[payloadLength];
        var signature = new byte[signatureLength];
        await pipe.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(signature, token).ConfigureAwait(false);
        return TheSandboxLauncherUpdateManifest.Verify(payload, signature, pinnedSpki, now);
    }

    internal static async Task SignalAsync(Stream stream, byte signal, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { signal }, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task RequireSignalAsync(Stream stream, byte signal, CancellationToken token)
    {
        byte[] reply = new byte[1];
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reply[0] != signal) throw new InvalidDataException("Invalid launcher update worker signal.");
    }

    private static void CheckLengths(int payload, int signature)
    {
        if (payload is <= 0 or > TheSandboxLauncherUpdateManifest.MaximumManifestBytes || signature is < 88 or > 92)
            throw new InvalidDataException("The launcher update worker handoff exceeds its size limits.");
    }
}
