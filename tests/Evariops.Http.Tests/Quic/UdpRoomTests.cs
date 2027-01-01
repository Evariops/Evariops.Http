using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>The memory that datagrams leave from: of one connection at a time, whatever becomes of them.</summary>
public sealed class UdpRoomTests
{
    /// <summary>One that is given back twice would be of two connections at once, and a client would get the bytes of another.</summary>
    [Fact]
    public void One_that_is_given_back_twice_is_had_once()
    {
        for (int i = 0; i < 100; i++)
        {
            UdpRoom room = UdpRoom.Take();
            room.Dispose();
            room.Dispose();
            UdpRoom[] taken = [.. Enumerable.Range(0, 8).Select(static _ => UdpRoom.Take())];
            Assert.Equal(taken.Length, taken.Distinct().Count());
            Array.ForEach(taken, static r => r.Dispose());
        }
    }

    /// <summary>When the kernel has taken some of them, the others lie at the beginning, whether there are more or fewer of them than of those.</summary>
    [Theory]
    [InlineData(1200, 64_000)]
    [InlineData(60_000, 64_000)]
    [InlineData(0, 300)]
    public void What_did_not_leave_waits_from_the_beginning(int left, int length)
    {
        using UdpRoom room = UdpRoom.Take();
        new Random(1).NextBytes(room.Memory.Span);
        byte[] rest = room.Memory[left..length].ToArray();
        Assert.Equal(rest.Length, room.KeepFrom(left, length));
        Assert.True(room.Memory.Span[..rest.Length].SequenceEqual(rest));
    }
}
