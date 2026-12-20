using Gcs.Core.Serial;

namespace Gcs.Core.Tests;

public class MessageTests
{
    public static TheoryData<NodeMessage> AllMessages() => new()
    {
        new TxRequest(NodeId.NodeB, 7, true, "merhaba, çalışıyor mu?"),
        new TxStatus(7, TxState.SentViaRelay, 2),
        new RxIndication(NodeId.NodeB, NodeId.NodeA, 12, -118.3, -6.5, true, "evet 👍"),
        FrameTests.SampleTelemetry(),
        new Alert(NodeId.Relay, AlertCode.LowBattery, 6350),
        new LinkTable([
            new LinkEntry(NodeId.NodeA, NodeId.NodeB, -131.0, -14.2, 0, LinkState.Down),
            new LinkEntry(NodeId.NodeA, NodeId.Relay, -88.4, 7.5, 100, LinkState.Ok),
            new LinkEntry(NodeId.Relay, NodeId.NodeB, -119.9, -2.0, 83, LinkState.Weak),
        ]),
        new RadioConfig(),
        new RadioConfig(868_300, 125, 7, 5, -3, 6600),
        new ConfigRequest(),
    };

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void EveryMessage_SurvivesEncodeParseDecode(NodeMessage message)
    {
        var frames = new FrameParser().Push(message.ToFrameBytes());

        var frame = Assert.Single(frames);
        Assert.Equal(message.Type, frame.Type);
        Assert.True(NodeMessageCodec.TryDecode(frame, out var decoded, out var error), error);
        Assert.Equal(message, decoded);
    }

    [Fact]
    public void FixedSizePayloads_HaveTheDocumentedLength()
    {
        Assert.Equal(Telemetry.PayloadSize, FrameTests.SampleTelemetry().ToPayload().Length);
        Assert.Equal(RadioConfig.PayloadSize, new RadioConfig().ToPayload().Length);
        Assert.Equal(4, new TxStatus(1, TxState.Queued, 0).ToPayload().Length);
        Assert.Equal(4, new Alert(1, AlertCode.GpsLost, 0).ToPayload().Length);
        Assert.Equal(1 + 2 * LinkTable.EntrySize,
            new LinkTable([new LinkEntry(1, 2, -100, 0, 50, LinkState.Weak), new LinkEntry(1, 3, -90, 5, 100, LinkState.Ok)]).ToPayload().Length);
    }

    [Fact]
    public void DefaultRadioConfig_IsTheSrsProfile()
    {
        var c = new RadioConfig();
        Assert.Equal((868_100u, (ushort)125, (byte)9, (byte)5, (sbyte)14, (ushort)6400),
            (c.FrequencyKhz, c.BandwidthKhz, c.SpreadingFactor, c.CodingRateDenominator, c.TxPowerDbm, c.LowBatteryMv));
    }

    [Fact]
    public void Text_LongerThan200Bytes_IsRejected()
    {
        // 101 'ğ' = 202 bytes in UTF-8.
        Assert.Throws<ArgumentException>(() => new TxRequest(NodeId.NodeB, 1, false, new string('ğ', 101)).ToPayload());
    }

    [Fact]
    public void Decode_ReportsShortPayloadsAndUnknownTypes()
    {
        Assert.False(NodeMessageCodec.TryDecode(new Frame(FrameType.Telemetry, new byte[10]), out _, out var shortError));
        Assert.Contains("too short", shortError);

        Assert.False(NodeMessageCodec.TryDecode(new Frame(FrameType.TxStatus, new byte[6]), out _, out var extraError));
        Assert.Contains("extra bytes", extraError);

        Assert.False(NodeMessageCodec.TryDecode(new Frame((FrameType)0x42, []), out _, out var typeError));
        Assert.Contains("0x42", typeError);
    }

    [Fact]
    public void Telemetry_KeepsGpsToSevenDecimalsAndRssiToTenths()
    {
        var t = FrameTests.SampleTelemetry() with { Latitude = 39.81937312, RssiDbm = -112.46 };
        NodeMessageCodec.TryDecode(new Frame(FrameType.Telemetry, t.ToPayload()), out var m, out _);
        var back = (Telemetry)m!;

        Assert.Equal(39.8193731, back.Latitude, 7);
        Assert.Equal(-112.5, back.RssiDbm, 1);
        Assert.Equal(7.42, back.BatteryV, 3);
    }
}
