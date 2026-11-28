using System.Text;
using System.Text.Json;

namespace PharmaDocShare.Core.Protocol;

/// <summary>
/// Represents a single protocol packet with a 10-byte header (4 magic + 2 type + 4 length) and variable-length payload.
/// </summary>
public sealed class Packet
{
    /// <summary>Protocol magic bytes identifying a PharmaDocShare packet.</summary>
    public static readonly byte[] Magic = "PDSH"u8.ToArray();

    /// <summary>Header size in bytes: 4 (magic) + 2 (type) + 4 (length).</summary>
    public const int HeaderSize = 10;

    /// <summary>Maximum allowed payload size (1 GB).</summary>
    public const int MaxPayloadSize = 1_073_741_824;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    /// <summary>Message type identifier.</summary>
    public ushort Type { get; set; }

    /// <summary>Raw payload bytes (may be empty for header-only messages like heartbeats).</summary>
    public byte[] Payload { get; set; } = [];

    /// <summary>
    /// Serializes this packet into a byte array with the protocol framing format:
    /// [4 magic][2 type big-endian][4 length big-endian][payload].
    /// </summary>
    public byte[] Serialize()
    {
        var buffer = new byte[HeaderSize + Payload.Length];

        // Magic bytes
        Buffer.BlockCopy(Magic, 0, buffer, 0, 4);

        // Type (big-endian)
        buffer[4] = (byte)(Type >> 8);
        buffer[5] = (byte)(Type & 0xFF);

        // Payload length (big-endian)
        int length = Payload.Length;
        buffer[6] = (byte)((length >> 24) & 0xFF);
        buffer[7] = (byte)((length >> 16) & 0xFF);
        buffer[8] = (byte)((length >> 8) & 0xFF);
        buffer[9] = (byte)(length & 0xFF);

        // Payload
        if (Payload.Length > 0)
        {
            Buffer.BlockCopy(Payload, 0, buffer, HeaderSize, Payload.Length);
        }

        return buffer;
    }

    /// <summary>
    /// Deserializes a packet from a byte array that includes the header and payload.
    /// </summary>
    /// <param name="data">Raw bytes to deserialize.</param>
    /// <returns>The deserialized packet.</returns>
    /// <exception cref="ArgumentException">Thrown when the data is too short or magic bytes don't match.</exception>
    /// <exception cref="InvalidDataException">Thrown when the payload exceeds the maximum allowed size.</exception>
    public static Packet Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (data.Length < HeaderSize)
        {
            throw new ArgumentException($"Data is too short ({data.Length} bytes); minimum is {HeaderSize} bytes.", nameof(data));
        }

        // Validate magic
        if (data[0] != Magic[0] || data[1] != Magic[1] || data[2] != Magic[2] || data[3] != Magic[3])
        {
            throw new ArgumentException("Invalid magic bytes – not a PharmaDocShare packet.", nameof(data));
        }

        ushort type = (ushort)((data[4] << 8) | data[5]);

        int payloadLength = (data[6] << 24) | (data[7] << 16) | (data[8] << 8) | data[9];

        if (payloadLength < 0 || payloadLength > MaxPayloadSize)
        {
            throw new InvalidDataException($"Payload length {payloadLength} exceeds maximum of {MaxPayloadSize} bytes.");
        }

        if (data.Length < HeaderSize + payloadLength)
        {
            throw new ArgumentException($"Data is too short for declared payload length ({payloadLength}).", nameof(data));
        }

        byte[] payload = new byte[payloadLength];
        if (payloadLength > 0)
        {
            Buffer.BlockCopy(data, HeaderSize, payload, 0, payloadLength);
        }

        return new Packet { Type = type, Payload = payload };
    }

    /// <summary>
    /// Creates a packet with the given type and serializes the payload object as JSON.
    /// </summary>
    /// <param name="type">Message type identifier.</param>
    /// <param name="payload">Object to serialize as the packet payload.</param>
    /// <returns>A new <see cref="Packet"/> instance.</returns>
    public static Packet Create(ushort type, object payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        return new Packet { Type = type, Payload = jsonBytes };
    }

    /// <summary>
    /// Creates a packet with no payload (header only).
    /// </summary>
    /// <param name="type">Message type identifier.</param>
    /// <returns>A new <see cref="Packet"/> instance with an empty payload.</returns>
    public static Packet CreateEmpty(ushort type)
    {
        return new Packet { Type = type, Payload = [] };
    }

    /// <summary>
    /// Deserializes the JSON payload to the specified type.
    /// </summary>
    /// <typeparam name="T">Target deserialization type.</typeparam>
    /// <returns>Deserialized object, or default if the payload is empty.</returns>
    /// <exception cref="InvalidOperationException">Thrown when deserialization returns null.</exception>
    public T GetPayload<T>()
    {
        if (Payload.Length == 0)
        {
            throw new InvalidOperationException("Cannot deserialize an empty payload.");
        }

        return JsonSerializer.Deserialize<T>(Payload, JsonOptions)
               ?? throw new InvalidOperationException($"Failed to deserialize payload to {typeof(T).Name}.");
    }

    /// <summary>
    /// Gets the payload as a UTF-8 string (for debugging).
    /// </summary>
    public string GetPayloadString()
    {
        return Payload.Length == 0 ? string.Empty : Encoding.UTF8.GetString(Payload);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"Packet[Type=0x{Type:X2} ({MessageType.GetName(Type)}), PayloadSize={Payload.Length}]";
    }
}
