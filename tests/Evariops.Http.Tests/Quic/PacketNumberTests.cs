using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>Numbers of which the last bytes are sent come back whole (RFC 9000, 17.1).</summary>
public sealed class PacketNumberTests
{
    /// <summary>The examples of RFC 9000, A.2 and A.3.</summary>
    [Fact]
    public void They_are_those_of_the_RFC()
    {
        Assert.Equal(2, PacketNumber.LengthOf(0xAC5C02, 0xABE8B3));
        Assert.Equal(3, PacketNumber.LengthOf(0xACE8FE, 0xABE8B3));
        Assert.Equal(0xA82F9B32, PacketNumber.Restore([0x9B, 0x32], 0xA82F30EA));
    }

    [Theory]
    [InlineData(0, -1, 1)]
    [InlineData(127, -1, 1)]
    [InlineData(128, -1, 2)]
    [InlineData(1128, 1000, 1)]
    [InlineData(1129, 1000, 2)]
    [InlineData((1L << 31) + 5, 5, 4)]
    [InlineData((1L << 31) + 6, 5, 5)]
    public void They_take_the_bytes_that_tell_them_apart(long number, long acknowledged, int expected) => Assert.Equal(expected, PacketNumber.LengthOf(number, acknowledged));

    /// <summary>Whatever the client has received since it last said so: from that packet on, up to the one right before this.</summary>
    [Fact]
    public void They_come_back_whole()
    {
        var bytes = new byte[PacketNumber.MostBytes];
        foreach (long acknowledged in (long[])[-1, 0, 100, 255, 256, 65_530, (1L << 32) - 3, (1L << 62) - 5_000_000])
        {
            foreach (long under in (long[])[1, 2, 100, 128, 129, 255, 256, 32_768, 32_769, 70_000, 4_000_000])
            {
                long number = acknowledged + under;
                Span<byte> sent = bytes.AsSpan(0, PacketNumber.LengthOf(number, acknowledged));
                PacketNumber.Write(sent, number);
                foreach (long largest in (long[])[acknowledged, acknowledged + under / 2, number - 1])
                    Assert.Equal(number, PacketNumber.Restore(sent, largest));
            }
        }
    }

    /// <summary>One that is late is known too, as long as it is less late than half of what its bytes can tell.</summary>
    [Fact]
    public void They_may_be_late()
    {
        Assert.Equal(1000 - 100, PacketNumber.Restore([(1000 - 100) & 0xFF], 1000));
        Assert.Equal(0, PacketNumber.Restore([0], 100));
        Assert.Equal(255, PacketNumber.Restore([255], 100)); // and not one below 0
        Assert.Equal(512, PacketNumber.Restore([0], 383)); // as far behind as ahead: ahead
        Assert.Equal(257, PacketNumber.Restore([1], 383));
    }
}
