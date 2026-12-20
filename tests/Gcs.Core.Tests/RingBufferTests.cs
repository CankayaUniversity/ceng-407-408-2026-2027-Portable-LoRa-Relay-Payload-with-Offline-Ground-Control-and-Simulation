using Gcs.Core.Serial;

namespace Gcs.Core.Tests;

public class RingBufferTests
{
    [Fact]
    public void WriteAndReadAcrossTheWrapPoint()
    {
        var ring = new RingBuffer(8);
        ring.Write([1, 2, 3, 4, 5, 6]);
        ring.Discard(4);
        ring.Write([7, 8, 9, 10, 11]);   // wraps

        var all = new byte[ring.Count];
        ring.CopyTo(0, all);
        Assert.Equal(new byte[] { 5, 6, 7, 8, 9, 10, 11 }, all);
        Assert.Equal(9, ring[4]);
    }

    [Fact]
    public void Overflow_DropsTheOldestBytes()
    {
        var ring = new RingBuffer(4);
        ring.Write([1, 2, 3]);
        int dropped = ring.Write([4, 5, 6]);

        var all = new byte[ring.Count];
        ring.CopyTo(0, all);
        Assert.Equal(2, dropped);
        Assert.Equal(new byte[] { 3, 4, 5, 6 }, all);
        Assert.Equal(2, ring.Dropped);
    }

    [Fact]
    public void WriteLargerThanCapacity_KeepsTheNewestBytes()
    {
        var ring = new RingBuffer(3);
        ring.Write([9]);
        int dropped = ring.Write([1, 2, 3, 4, 5]);

        var all = new byte[ring.Count];
        ring.CopyTo(0, all);
        Assert.Equal(3, dropped);
        Assert.Equal(new byte[] { 3, 4, 5 }, all);
    }
}
