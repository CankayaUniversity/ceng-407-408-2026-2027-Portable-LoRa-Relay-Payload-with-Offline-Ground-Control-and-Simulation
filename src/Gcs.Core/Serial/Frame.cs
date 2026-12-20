using System.Buffers.Binary;

namespace Gcs.Core.Serial;

/// <summary>Frame types on the GCS ↔ Node A serial link (see docs/serial-protocol.md).</summary>
public enum FrameType : byte
{
    TxRequest = 0x01,
    TxStatus = 0x02,
    RxIndication = 0x03,
    Telemetry = 0x04,
    Alert = 0x05,
    LinkTable = 0x06,
    Config = 0x07,
}

/// <summary>One decoded frame: its type and raw payload (CRC already checked).</summary>
public sealed record Frame(FrameType Type, byte[] Payload);

/// <summary>
/// Frame layout: <c>0xAA | type (1) | length (uint16 LE) | payload | CRC-16 (uint16 LE)</c>.
/// The CRC (<see cref="Crc16"/>) covers type, length and payload, not the start byte.
/// </summary>
public static class FrameCodec
{
    public const byte StartByte = 0xAA;
    public const int HeaderSize = 4;   // start, type, length
    public const int CrcSize = 2;
    public const int Overhead = HeaderSize + CrcSize;
    /// <summary>Largest payload either side may send. Longer length fields are treated as noise.</summary>
    public const int MaxPayload = 512;

    public static byte[] Encode(FrameType type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new ArgumentException($"Payload is {payload.Length} bytes, the limit is {MaxPayload}.", nameof(payload));

        var frame = new byte[Overhead + payload.Length];
        frame[0] = StartByte;
        frame[1] = (byte)type;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        ushort crc = Crc16.Compute(frame.AsSpan(1, HeaderSize - 1 + payload.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(HeaderSize + payload.Length), crc);
        return frame;
    }

    public static byte[] Encode(Frame frame) => Encode(frame.Type, frame.Payload);
}
