using System.Buffers.Binary;
using System.Text;

namespace Gcs.Core.Serial;

/// <summary>Node IDs used in frames.</summary>
public static class NodeId
{
    public const byte NodeA = 1;
    public const byte NodeB = 2;
    public const byte Relay = 3;
    public const byte Broadcast = 0xFF;

    public static string Name(byte id) => id switch
    {
        NodeA => "Node A",
        NodeB => "Node B",
        Relay => "Relay",
        Broadcast => "All",
        _ => $"Node {id}",
    };
}

public enum TxState : byte
{
    Queued = 0,
    SentDirect = 1,
    SentViaRelay = 2,
    Acked = 3,
    Failed = 4,
}

public enum AlertCode : byte
{
    LowBattery = 1,
    LinkLost = 2,
    LinkRestored = 3,
    BufferFull = 4,
    GpsLost = 5,
}

public enum LinkState : byte
{
    Down = 0,
    Weak = 1,
    Ok = 2,
}

/// <summary>
/// A message on the GCS ↔ Node A serial link. Field layouts are in docs/serial-protocol.md;
/// all integers are little-endian. RSSI and SNR are sent as tenths (−1234 = −123.4 dBm).
/// </summary>
public abstract record NodeMessage
{
    public abstract FrameType Type { get; }
    protected abstract void WritePayload(BinaryWriterLe w);

    public byte[] ToPayload()
    {
        var w = new BinaryWriterLe();
        WritePayload(w);
        return w.ToArray();
    }

    public byte[] ToFrameBytes() => FrameCodec.Encode(Type, ToPayload());
}

/// <summary>GCS → Node A: send a text message.</summary>
public sealed record TxRequest(byte Destination, ushort MessageId, bool AckRequired, string Text) : NodeMessage
{
    public const int MaxTextBytes = 200;
    public override FrameType Type => FrameType.TxRequest;

    protected override void WritePayload(BinaryWriterLe w)
    {
        w.U8(Destination); w.U16(MessageId); w.U8((byte)(AckRequired ? 1 : 0));
        w.Text(Text, MaxTextBytes);
    }

    internal static TxRequest Read(BinaryReaderLe r) =>
        new(r.U8(), r.U16(), (r.U8() & 1) != 0, r.RestText(MaxTextBytes));
}

/// <summary>Node A → GCS: what happened to a <see cref="TxRequest"/>.</summary>
public sealed record TxStatus(ushort MessageId, TxState State, byte Retries) : NodeMessage
{
    public override FrameType Type => FrameType.TxStatus;
    protected override void WritePayload(BinaryWriterLe w) { w.U16(MessageId); w.U8((byte)State); w.U8(Retries); }
    internal static TxStatus Read(BinaryReaderLe r) => new(r.U16(), (TxState)r.U8(), r.U8());
}

/// <summary>Node A → GCS: a text message received over LoRa.</summary>
public sealed record RxIndication(byte Source, byte Destination, ushort MessageId, double RssiDbm, double SnrDb, bool ViaRelay, string Text) : NodeMessage
{
    public override FrameType Type => FrameType.RxIndication;

    protected override void WritePayload(BinaryWriterLe w)
    {
        w.U8(Source); w.U8(Destination); w.U16(MessageId);
        w.Tenths(RssiDbm); w.Tenths(SnrDb); w.U8((byte)(ViaRelay ? 1 : 0));
        w.Text(Text, TxRequest.MaxTextBytes);
    }

    internal static RxIndication Read(BinaryReaderLe r) =>
        new(r.U8(), r.U8(), r.U16(), r.Tenths(), r.Tenths(), (r.U8() & 1) != 0, r.RestText(TxRequest.MaxTextBytes));
}

/// <summary>Node → GCS: periodic status of one node (Node A forwards B's and the relay's).</summary>
public sealed record Telemetry(
    byte Node,
    ushort Sequence,
    uint UptimeS,
    ushort BatteryMv,
    byte StateOfChargePct,
    byte BufferUsed,
    byte BufferCapacity,
    ushort AirtimePermille,
    double RssiDbm,
    double SnrDb,
    double Latitude,
    double Longitude,
    double AltitudeM,
    bool GpsFix,
    ushort CrcErrors,
    ushort TxFailures) : NodeMessage
{
    public const int PayloadSize = 33;
    public override FrameType Type => FrameType.Telemetry;
    public double BatteryV => BatteryMv / 1000.0;

    protected override void WritePayload(BinaryWriterLe w)
    {
        w.U8(Node); w.U16(Sequence); w.U32(UptimeS);
        w.U16(BatteryMv); w.U8(StateOfChargePct);
        w.U8(BufferUsed); w.U8(BufferCapacity); w.U16(AirtimePermille);
        w.Tenths(RssiDbm); w.Tenths(SnrDb);
        w.I32((int)System.Math.Round(Latitude * 1e7)); w.I32((int)System.Math.Round(Longitude * 1e7));
        w.Tenths(AltitudeM); w.U8((byte)(GpsFix ? 1 : 0));
        w.U16(CrcErrors); w.U16(TxFailures);
    }

    internal static Telemetry Read(BinaryReaderLe r) => new(
        r.U8(), r.U16(), r.U32(), r.U16(), r.U8(), r.U8(), r.U8(), r.U16(),
        r.Tenths(), r.Tenths(), r.I32() / 1e7, r.I32() / 1e7, r.Tenths(), (r.U8() & 1) != 0,
        r.U16(), r.U16());
}

/// <summary>Node → GCS: an event the operator must see. <see cref="Value"/> depends on the code (mV for low battery).</summary>
public sealed record Alert(byte Node, AlertCode Code, short Value) : NodeMessage
{
    public override FrameType Type => FrameType.Alert;
    protected override void WritePayload(BinaryWriterLe w) { w.U8(Node); w.U8((byte)Code); w.I16(Value); }
    internal static Alert Read(BinaryReaderLe r) => new(r.U8(), (AlertCode)r.U8(), r.I16());
}

public sealed record LinkEntry(byte From, byte To, double RssiDbm, double SnrDb, byte PdrPct, LinkState State);

/// <summary>Node A → GCS: current quality of every link Node A knows about.</summary>
public sealed record LinkTable(IReadOnlyList<LinkEntry> Links) : NodeMessage
{
    public const int EntrySize = 8;
    public override FrameType Type => FrameType.LinkTable;

    protected override void WritePayload(BinaryWriterLe w)
    {
        if (Links.Count > byte.MaxValue) throw new ArgumentException("At most 255 links.");
        w.U8((byte)Links.Count);
        foreach (var l in Links)
        {
            w.U8(l.From); w.U8(l.To); w.Tenths(l.RssiDbm); w.Tenths(l.SnrDb); w.U8(l.PdrPct); w.U8((byte)l.State);
        }
    }

    internal static LinkTable Read(BinaryReaderLe r)
    {
        int n = r.U8();
        var links = new LinkEntry[n];
        for (int i = 0; i < n; i++)
            links[i] = new LinkEntry(r.U8(), r.U8(), r.Tenths(), r.Tenths(), r.U8(), (LinkState)r.U8());
        return new LinkTable(links);
    }

    public bool Equals(LinkTable? other) => other is not null && Links.SequenceEqual(other.Links);
    public override int GetHashCode() => Links.Count;
}

/// <summary>
/// Radio settings. GCS → Node A sets them; Node A answers with the settings it applied.
/// Defaults are the SRS FR1 profile: 868.1 MHz, 125 kHz, SF9, CR 4/5, +14 dBm, low battery 6.4 V.
/// </summary>
public sealed record RadioConfig(uint FrequencyKhz = 868_100, ushort BandwidthKhz = 125, byte SpreadingFactor = 9,
    byte CodingRateDenominator = 5, sbyte TxPowerDbm = 14, ushort LowBatteryMv = 6400) : NodeMessage
{
    public const int PayloadSize = 11;
    public override FrameType Type => FrameType.Config;

    protected override void WritePayload(BinaryWriterLe w)
    {
        w.U32(FrequencyKhz); w.U16(BandwidthKhz); w.U8(SpreadingFactor);
        w.U8(CodingRateDenominator); w.U8(unchecked((byte)TxPowerDbm)); w.U16(LowBatteryMv);
    }

    internal static RadioConfig Read(BinaryReaderLe r) =>
        new(r.U32(), r.U16(), r.U8(), r.U8(), unchecked((sbyte)r.U8()), r.U16());
}

/// <summary>GCS → Node A: CONFIG with an empty payload asks Node A to send its current <see cref="RadioConfig"/>.</summary>
public sealed record ConfigRequest : NodeMessage
{
    public override FrameType Type => FrameType.Config;
    protected override void WritePayload(BinaryWriterLe w) { }
}

public static class NodeMessageCodec
{
    /// <summary>Decodes a checked frame. Returns false with a reason if the payload does not match the type.</summary>
    public static bool TryDecode(Frame frame, out NodeMessage? message, out string? error)
    {
        message = null;
        error = null;
        var r = new BinaryReaderLe(frame.Payload);
        try
        {
            message = frame.Type switch
            {
                FrameType.TxRequest => TxRequest.Read(r),
                FrameType.TxStatus => TxStatus.Read(r),
                FrameType.RxIndication => RxIndication.Read(r),
                FrameType.Telemetry => Telemetry.Read(r),
                FrameType.Alert => Alert.Read(r),
                FrameType.LinkTable => LinkTable.Read(r),
                FrameType.Config when frame.Payload.Length == 0 => new ConfigRequest(),
                FrameType.Config => RadioConfig.Read(r),
                _ => null,
            };
        }
        catch (EndOfStreamException)
        {
            error = $"{frame.Type}: payload too short ({frame.Payload.Length} bytes)";
            return false;
        }
        catch (InvalidDataException ex)
        {
            error = $"{frame.Type}: {ex.Message}";
            return false;
        }
        if (message is null)
        {
            error = $"unknown frame type 0x{(byte)frame.Type:X2}";
            return false;
        }
        if (r.Remaining != 0)
        {
            error = $"{frame.Type}: {r.Remaining} extra bytes";
            message = null;
            return false;
        }
        return true;
    }
}

/// <summary>Little-endian writer for frame payloads.</summary>
public sealed class BinaryWriterLe
{
    private readonly List<byte> _bytes = new();

    public void U8(byte v) => _bytes.Add(v);
    public void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); _bytes.AddRange(b); }
    public void I16(short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, v); _bytes.AddRange(b); }
    public void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); _bytes.AddRange(b); }
    public void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); _bytes.AddRange(b); }

    /// <summary>A value in tenths as int16, clamped to the int16 range.</summary>
    public void Tenths(double v) => I16((short)System.Math.Clamp(System.Math.Round(v * 10), short.MinValue, short.MaxValue));

    /// <summary>UTF-8 text filling the rest of the payload.</summary>
    public void Text(string s, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length > maxBytes)
            throw new ArgumentException($"Text is {bytes.Length} bytes in UTF-8, the limit is {maxBytes}.");
        _bytes.AddRange(bytes);
    }

    public byte[] ToArray() => _bytes.ToArray();
}

/// <summary>Little-endian reader; throws <see cref="EndOfStreamException"/> when the payload is too short.</summary>
public sealed class BinaryReaderLe(byte[] data)
{
    private int _pos;

    public int Remaining => data.Length - _pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Remaining < n) throw new EndOfStreamException();
        var s = data.AsSpan(_pos, n);
        _pos += n;
        return s;
    }

    public byte U8() => Take(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public double Tenths() => I16() / 10.0;

    public string RestText(int maxBytes)
    {
        if (Remaining > maxBytes) throw new InvalidDataException($"text is {Remaining} bytes, the limit is {maxBytes}");
        return Encoding.UTF8.GetString(Take(Remaining));
    }
}
