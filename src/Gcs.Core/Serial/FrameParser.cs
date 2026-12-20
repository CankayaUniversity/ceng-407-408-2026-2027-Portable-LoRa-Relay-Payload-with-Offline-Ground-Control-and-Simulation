using System.Buffers.Binary;

namespace Gcs.Core.Serial;

/// <summary>
/// Turns a raw serial byte stream into frames. Bytes arrive in arbitrary chunks; a frame split
/// across reads is joined. Bytes before a start byte, length fields above
/// <see cref="FrameCodec.MaxPayload"/> and frames with a wrong CRC are skipped, and parsing
/// continues at the next <c>0xAA</c>. Not thread-safe: call <see cref="Push"/> from one thread.
/// </summary>
public sealed class FrameParser
{
    private readonly RingBuffer _buffer;
    private readonly byte[] _scratch = new byte[FrameCodec.Overhead + FrameCodec.MaxPayload];

    public FrameParser(int bufferCapacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferCapacity, FrameCodec.Overhead + FrameCodec.MaxPayload);
        _buffer = new RingBuffer(bufferCapacity);
    }

    public long FramesOk { get; private set; }
    public long CrcErrors { get; private set; }
    /// <summary>Bytes thrown away while looking for the next valid frame.</summary>
    public long BytesSkipped { get; private set; }
    /// <summary>Bytes lost because the ring buffer was full (reader too slow).</summary>
    public long BytesOverflowed => _buffer.Dropped;
    /// <summary>Bytes waiting for the rest of a frame.</summary>
    public int Pending => _buffer.Count;

    /// <summary>Adds received bytes and returns every complete, valid frame in them.</summary>
    public IReadOnlyList<Frame> Push(ReadOnlySpan<byte> bytes)
    {
        _buffer.Write(bytes);
        var frames = new List<Frame>();

        while (_buffer.Count > 0)
        {
            if (_buffer[0] != FrameCodec.StartByte)
            {
                Skip(1);
                continue;
            }
            if (_buffer.Count < FrameCodec.HeaderSize) break;

            int length = _buffer[2] | (_buffer[3] << 8);
            if (length > FrameCodec.MaxPayload)
            {
                Skip(1);   // not a real start byte
                continue;
            }

            int total = FrameCodec.Overhead + length;
            if (_buffer.Count < total) break;

            var span = _scratch.AsSpan(0, total);
            _buffer.CopyTo(0, span);
            ushort expected = BinaryPrimitives.ReadUInt16LittleEndian(span[(FrameCodec.HeaderSize + length)..]);
            ushort actual = Crc16.Compute(span[1..(FrameCodec.HeaderSize + length)]);
            if (expected != actual)
            {
                CrcErrors++;
                Skip(1);   // a real frame may start inside this one
                continue;
            }

            frames.Add(new Frame((FrameType)span[1], span.Slice(FrameCodec.HeaderSize, length).ToArray()));
            _buffer.Discard(total);
            FramesOk++;
        }
        return frames;
    }

    private void Skip(int n)
    {
        _buffer.Discard(n);
        BytesSkipped += n;
    }
}
