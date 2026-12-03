using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TheSandbox.Plugin.Authentication;

#nullable enable
namespace TheSandbox.Plugin.Launch;

internal static class LaunchPipeProtocol
{
    internal const string ArgumentName = "--sandbox-launch-pipe";
    internal const string NamePrefix = "TheSandbox.Launch.";

    private static ReadOnlySpan<byte> Magic => "TSLP"u8;
    private const byte Version = 2;
    private const byte ChallengeType = 1;
    private const byte ConfigurationType = 2;
    private const int HeaderSize = 8;
    private const int ProofLength = 43;
    private const int TicketLength = 46;
    private const int TicketPayloadLength = TicketLength + sizeof(long);
    private const int MaxOriginBytes = 512;

    internal static Uri ValidateOrigin(Uri address)
    {
        Uri origin = AuthWire.NormalizeOrigin(address);
        if (Encoding.UTF8.GetByteCount(origin.AbsoluteUri) > MaxOriginBytes)
            throw new InvalidDataException("The launcher's AuthServer origin is too long.");
        return origin;
    }

    internal static async Task<string> ReadChallengeAsync(Stream channel, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        await channel.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual(Magic) || header[4] != Version || header[5] != ChallengeType ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6)) != ProofLength)
            throw InvalidFrame();

        var payload = new byte[ProofLength];
        await channel.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        string challenge = Encoding.ASCII.GetString(payload);
        if (!IsCanonicalProof(challenge))
            throw InvalidFrame();

        return challenge;
    }

    internal static bool IsCurrentTicket(LauncherLaunchTicket? ticket)
    {
        return ticket?.Ticket is { Length: TicketLength } value &&
            value.StartsWith("lt_", StringComparison.Ordinal) && IsCanonicalProof(value.AsSpan(3)) &&
            ticket.ExpiresAt.ToUnixTimeSeconds() > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    internal static async Task WriteConfigurationAsync(Stream channel, Uri origin, LauncherLaunchTicket? ticket,
        CancellationToken token)
    {
        string address = origin.AbsoluteUri;
        int originBytes = Encoding.UTF8.GetByteCount(address);
        int payloadBytes = sizeof(ushort) + originBytes + (ticket is null ? 0 : TicketPayloadLength);
        byte[] frame = CreateHeader(ConfigurationType, checked((ushort)payloadBytes));
        try
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(HeaderSize), checked((ushort)originBytes));
            int originOffset = HeaderSize + sizeof(ushort);
            Encoding.UTF8.GetBytes(address, frame.AsSpan(originOffset, originBytes));
            if (ticket is not null)
            {
                int ticketOffset = originOffset + originBytes;
                Encoding.ASCII.GetBytes(ticket.Ticket, frame.AsSpan(ticketOffset, TicketLength));
                BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(ticketOffset + TicketLength),
                    ticket.ExpiresAt.ToUnixTimeSeconds());
            }
            await channel.WriteAsync(frame, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    private static byte[] CreateHeader(byte kind, ushort payloadLength)
    {
        var frame = new byte[HeaderSize + payloadLength];
        Magic.CopyTo(frame);
        frame[4] = Version;
        frame[5] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), payloadLength);
        return frame;
    }

    private static bool IsCanonicalProof(ReadOnlySpan<char> encoded)
    {
        Span<byte> decoded = stackalloc byte[32];
        try
        {
            return encoded.Length == ProofLength && Base64Url.TryDecodeFromChars(encoded, decoded, out int decodedLength) &&
                decodedLength == decoded.Length && encoded.SequenceEqual(Base64Url.EncodeToString(decoded));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private static InvalidDataException InvalidFrame() => new("Invalid launch handoff frame.");
}
