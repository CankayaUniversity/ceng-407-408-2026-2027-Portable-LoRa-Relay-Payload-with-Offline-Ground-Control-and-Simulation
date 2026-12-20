namespace Gcs.Core.Serial;

/// <summary>
/// Fixed-size byte ring buffer between the serial read loop and the frame parser.
/// When a write does not fit, the oldest bytes are dropped (the parser then resynchronises).
/// Not thread-safe: one reader thread writes and parses.
/// </summary>
public sealed class RingBuffer
{
    private readonly byte[] _data;
    private int _head;   // index of the oldest byte

    public RingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _data = new byte[capacity];
    }

    public int Capacity => _data.Length;
    public int Count { get; private set; }

    /// <summary>Total bytes dropped because the buffer was full.</summary>
    public long Dropped { get; private set; }

    public byte this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return _data[(_head + index) % _data.Length];
        }
    }

    /// <summary>Appends bytes; returns how many old bytes were dropped to make room.</summary>
    public int Write(ReadOnlySpan<byte> bytes)
    {
        int dropped = 0;
        if (bytes.Length >= _data.Length)
        {
            // Only the newest Capacity bytes can be kept.
            dropped = Count + bytes.Length - _data.Length;
            bytes = bytes[^_data.Length..];
            _head = 0;
            Count = 0;
        }
        else if (Count + bytes.Length > _data.Length)
        {
            dropped = Count + bytes.Length - _data.Length;
            Discard(dropped);
        }

        int tail = (_head + Count) % _data.Length;
        int first = System.Math.Min(bytes.Length, _data.Length - tail);
        bytes[..first].CopyTo(_data.AsSpan(tail));
        bytes[first..].CopyTo(_data);
        Count += bytes.Length;
        Dropped += dropped;
        return dropped;
    }

    /// <summary>Copies <paramref name="destination"/>.Length bytes starting at <paramref name="offset"/> without removing them.</summary>
    public void CopyTo(int offset, Span<byte> destination)
    {
        if (offset < 0 || offset + destination.Length > Count) throw new ArgumentOutOfRangeException(nameof(offset));
        int start = (_head + offset) % _data.Length;
        int first = System.Math.Min(destination.Length, _data.Length - start);
        _data.AsSpan(start, first).CopyTo(destination);
        _data.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
    }

    /// <summary>Removes the oldest <paramref name="count"/> bytes.</summary>
    public void Discard(int count)
    {
        if (count < 0 || count > Count) throw new ArgumentOutOfRangeException(nameof(count));
        _head = (_head + count) % _data.Length;
        Count -= count;
        if (Count == 0) _head = 0;
    }
}
