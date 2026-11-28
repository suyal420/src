using PharmaDocShare.Core.Crypto;
using Serilog;

namespace PharmaDocShare.Core.Protocol;

/// <summary>
/// Handles reading and writing <see cref="Packet"/> instances from/to a <see cref="Stream"/>
/// (typically an <see cref="System.Net.Security.SslStream"/>) using the protocol framing format.
/// Supports transparent End-to-End Encryption (E2EE) with AES-256-GCM when an <see cref="E2ESession"/> is provided.
/// </summary>
public static class PacketHandler
{
    private static readonly ILogger Logger = Log.ForContext(typeof(PacketHandler));

    /// <summary>
    /// Sends a packet to the stream without E2E payload encryption (used during initial handshake).
    /// </summary>
    public static Task SendPacketAsync(Stream stream, Packet packet, CancellationToken ct = default)
        => SendPacketAsync(stream, packet, null, ct);

    /// <summary>
    /// Sends a packet to the stream with optional transparent E2E AES-256-GCM encryption.
    /// </summary>
    /// <param name="stream">The target stream (e.g., SslStream).</param>
    /// <param name="packet">The packet to send.</param>
    /// <param name="e2e">Optional E2E encryption session. When provided, payload is encrypted with AES-256-GCM.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task SendPacketAsync(Stream stream, Packet packet, E2ESession? e2e, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(packet);

        byte[] payloadToSend = (e2e != null && packet.Payload.Length > 0)
            ? e2e.Encrypt(packet.Payload)
            : packet.Payload;

        byte[] data = SerializeWithPayload(packet.Type, payloadToSend);

        Logger.Verbose("Sending packet {PacketType} ({PayloadSize} bytes payload, E2E={IsEncrypted})",
            MessageType.GetName(packet.Type), payloadToSend.Length, e2e != null);

        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a single packet from the stream without E2E payload decryption.
    /// </summary>
    public static Task<Packet?> ReceivePacketAsync(Stream stream, CancellationToken ct = default)
        => ReceivePacketAsync(stream, null, ct);

    /// <summary>
    /// Reads a single packet from the stream with optional transparent E2E AES-256-GCM decryption.
    /// Returns null if the stream is closed / end-of-stream.
    /// </summary>
    /// <param name="stream">The source stream (e.g., SslStream).</param>
    /// <param name="e2e">Optional E2E encryption session. When provided, payload is decrypted with AES-256-GCM.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The received packet, or null if the stream ended.</returns>
    /// <exception cref="InvalidDataException">Thrown when magic bytes don't match or payload exceeds max size.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">Thrown if payload was tampered with or replayed.</exception>
    public static async Task<Packet?> ReceivePacketAsync(Stream stream, E2ESession? e2e, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // Read the 10-byte header
        byte[] header = new byte[Packet.HeaderSize];
        int headerBytesRead = await ReadExactAsync(stream, header, 0, Packet.HeaderSize, ct).ConfigureAwait(false);

        if (headerBytesRead == 0)
        {
            // Clean end-of-stream
            Logger.Debug("Stream ended (0 bytes read for header)");
            return null;
        }

        if (headerBytesRead < Packet.HeaderSize)
        {
            throw new InvalidDataException($"Incomplete header: expected {Packet.HeaderSize} bytes, got {headerBytesRead}.");
        }

        // Validate magic bytes
        if (header[0] != Packet.Magic[0] ||
            header[1] != Packet.Magic[1] ||
            header[2] != Packet.Magic[2] ||
            header[3] != Packet.Magic[3])
        {
            throw new InvalidDataException(
                $"Invalid magic bytes: 0x{header[0]:X2}{header[1]:X2}{header[2]:X2}{header[3]:X2}. " +
                $"Expected: 0x{Packet.Magic[0]:X2}{Packet.Magic[1]:X2}{Packet.Magic[2]:X2}{Packet.Magic[3]:X2}.");
        }

        // Parse type (big-endian)
        ushort type = (ushort)((header[4] << 8) | header[5]);

        // Parse payload length (big-endian)
        int payloadLength = (header[6] << 24) | (header[7] << 16) | (header[8] << 8) | header[9];

        if (payloadLength < 0 || payloadLength > Packet.MaxPayloadSize)
        {
            throw new InvalidDataException(
                $"Invalid payload length: {payloadLength}. Maximum allowed: {Packet.MaxPayloadSize}.");
        }

        // Read payload
        byte[] payload;
        if (payloadLength > 0)
        {
            payload = new byte[payloadLength];
            int payloadBytesRead = await ReadExactAsync(stream, payload, 0, payloadLength, ct).ConfigureAwait(false);

            if (payloadBytesRead < payloadLength)
            {
                throw new InvalidDataException(
                    $"Incomplete payload: expected {payloadLength} bytes, got {payloadBytesRead}.");
            }

            // Transparent E2E AES-256-GCM Decryption
            if (e2e != null)
            {
                payload = e2e.Decrypt(payload);
            }
        }
        else
        {
            payload = [];
        }

        var packet = new Packet { Type = type, Payload = payload };

        Logger.Verbose("Received packet {PacketType} ({PayloadSize} bytes payload, E2E={IsEncrypted})",
            MessageType.GetName(type), payload.Length, e2e != null);

        return packet;
    }

    private static byte[] SerializeWithPayload(ushort type, byte[] payload)
    {
        var buffer = new byte[Packet.HeaderSize + payload.Length];
        Buffer.BlockCopy(Packet.Magic, 0, buffer, 0, 4);
        buffer[4] = (byte)(type >> 8);
        buffer[5] = (byte)(type & 0xFF);
        int length = payload.Length;
        buffer[6] = (byte)((length >> 24) & 0xFF);
        buffer[7] = (byte)((length >> 16) & 0xFF);
        buffer[8] = (byte)((length >> 8) & 0xFF);
        buffer[9] = (byte)(length & 0xFF);
        if (payload.Length > 0)
        {
            Buffer.BlockCopy(payload, 0, buffer, Packet.HeaderSize, payload.Length);
        }
        return buffer;
    }

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes from the stream into <paramref name="buffer"/>.
    /// Handles partial reads by looping until all bytes are received or the stream ends.
    /// </summary>
    /// <param name="stream">Source stream.</param>
    /// <param name="buffer">Target buffer.</param>
    /// <param name="offset">Offset in the buffer to start writing.</param>
    /// <param name="count">Number of bytes to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Total number of bytes read. May be less than <paramref name="count"/> only if the stream ends.</returns>
    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int totalRead = 0;

        while (totalRead < count)
        {
            int bytesRead = await stream.ReadAsync(
                buffer.AsMemory(offset + totalRead, count - totalRead), ct).ConfigureAwait(false);

            if (bytesRead == 0)
            {
                // End of stream
                break;
            }

            totalRead += bytesRead;
        }

        return totalRead;
    }
}
