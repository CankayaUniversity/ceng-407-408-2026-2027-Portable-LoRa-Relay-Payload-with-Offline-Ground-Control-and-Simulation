using System.Text;
using Gcs.Core.Serial;

namespace Gcs.Core.Tests;

public class FrameTests
{
    [Fact]
    public void Crc16_MatchesTheCcittFalseCheckValue()
    {
        Assert.Equal(0x29B1, Crc16.Compute(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void DocumentedExample_EncodesToTheBytesInTheProtocolDoc()
    {
        // Same bytes as the example in docs/serial-protocol.md; CRC 0x90E7 is sent as E7 90.
        var bytes = new TxRequest(NodeId.NodeB, 7, true, "merhaba").ToFrameBytes();

        Assert.Equal(Convert.FromHexString("AA010B00020700016D657268616261E790"), bytes);
    }

    [Fact]
    public void Encode_RejectsOversizedPayload()
    {
        Assert.Throws<ArgumentException>(() => FrameCodec.Encode(FrameType.Telemetry, new byte[FrameCodec.MaxPayload + 1]));
    }

    [Fact]
    public void Parser_JoinsAFrameSplitAcrossReads()
    {
        var bytes = SampleTelemetry().ToFrameBytes();
        var parser = new FrameParser();

        for (int i = 0; i < bytes.Length - 1; i++)
            Assert.Empty(parser.Push(bytes.AsSpan(i, 1)));
        var frames = parser.Push(bytes.AsSpan(bytes.Length - 1));

        Assert.Single(frames);
        Assert.Equal(FrameType.Telemetry, frames[0].Type);
        Assert.Equal(0, parser.Pending);
    }

    [Fact]
    public void Parser_ReadsSeveralFramesFromOneRead()
    {
        var stream = Concat(
            SampleTelemetry().ToFrameBytes(),
            new Alert(NodeId.Relay, AlertCode.LowBattery, 6350).ToFrameBytes(),
            new TxStatus(7, TxState.Acked, 1).ToFrameBytes());

        var frames = new FrameParser().Push(stream);

        Assert.Equal([FrameType.Telemetry, FrameType.Alert, FrameType.TxStatus], frames.Select(f => f.Type));
    }

    [Fact]
    public void Parser_SkipsGarbageAndFalseStartBytes()
    {
        // Noise with false start bytes, one of them followed by an impossible length (0xFFFF).
        var noise = new byte[] { 0x00, 0x13, 0xAA, 0xFF, 0xFF, 0x55, 0xAA, 0x04 };
        var frame = SampleTelemetry().ToFrameBytes();
        var parser = new FrameParser();

        var frames = parser.Push(Concat(noise, frame));

        Assert.Single(frames);
        Assert.True(parser.BytesSkipped >= noise.Length - 2);
    }

    [Fact]
    public void Parser_DropsAFrameWithABadCrcAndKeepsTheNextOne()
    {
        var bad = new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.NodeB).ToFrameBytes();
        bad[5] ^= 0x01;   // flip one payload bit
        var good = new Alert(NodeId.NodeA, AlertCode.LinkRestored, NodeId.NodeB).ToFrameBytes();
        var parser = new FrameParser();

        var frames = parser.Push(Concat(bad, good));

        Assert.Single(frames);
        Assert.True(NodeMessageCodec.TryDecode(frames[0], out var msg, out _));
        Assert.Equal(AlertCode.LinkRestored, ((Alert)msg!).Code);
        Assert.Equal(1, parser.CrcErrors);
    }

    [Fact]
    public void Parser_FindsAFrameThatStartsInsideATruncatedOne()
    {
        // The link dropped bytes: the first frame is cut short and the next frame follows at once.
        var cut = SampleTelemetry().ToFrameBytes()[..20];
        var good = new TxStatus(3, TxState.SentViaRelay, 0).ToFrameBytes();
        var parser = new FrameParser();

        var frames = parser.Push(Concat(cut, good, good));

        // The cut frame swallows the start of what follows until its CRC fails; at least the last frame survives.
        Assert.NotEmpty(frames);
        Assert.All(frames, f => Assert.Equal(FrameType.TxStatus, f.Type));
        Assert.Equal(0, parser.Pending);
    }

    [Fact]
    public void Parser_SurvivesRandomNoiseBetweenFrames()
    {
        var rng = new Random(42);
        var parser = new FrameParser();
        int sent = 0, received = 0;

        for (int i = 0; i < 200; i++)
        {
            var noise = new byte[rng.Next(0, 40)];
            rng.NextBytes(noise);
            var frame = new TxStatus((ushort)i, TxState.SentDirect, 0).ToFrameBytes();
            sent++;
            var chunk = Concat(noise, frame);
            for (int pos = 0; pos < chunk.Length;)
            {
                int n = System.Math.Min(rng.Next(1, 16), chunk.Length - pos);
                received += parser.Push(chunk.AsSpan(pos, n)).Count(f => f.Type == FrameType.TxStatus);
                pos += n;
            }
        }

        // Noise can hide a frame only when it holds a false start byte whose bogus frame overlaps
        // the real one; that is rare, so nearly all frames must come through.
        Assert.True(received >= sent * 0.95, $"{received}/{sent} frames");
    }

    internal static Telemetry SampleTelemetry() => new(
        NodeId.Relay, 41, 3600, 7420, 78, 3, 32, 6, -112.5, -4.0,
        39.8193731, 32.5633509, 931.5, true, 2, 1);

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
