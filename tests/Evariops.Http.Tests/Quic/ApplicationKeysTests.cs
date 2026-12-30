using System.Security.Cryptography;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Tests.Quic;

/// <summary>Two ends of a connection, whose keys change under way (RFC 9001, 6): the server, and a client that is the same thing the other way round.</summary>
public sealed class ApplicationKeysTests : IDisposable
{
    private const int NumberAt = 1 + 8;

    /// <summary>One end, with the numbers of what it sends and of what has come.</summary>
    private sealed class End(byte[] theirs, byte[] ours, long updatesAfter) : IDisposable
    {
        private long _next, _largest = PacketNumber.None;

        public ApplicationKeys Keys { get; } = new(UnderTest.Cryptography, theirs, ours, updatesAfter) { IsConfirmed = true };

        /// <summary>A packet that says a number.</summary>
        public byte[] Send()
        {
            const int NumberLength = 2;
            var packet = new byte[NumberAt + NumberLength + 20 + PayloadKey.Tag];
            PacketHeader.WriteShort(packet, new byte[8], spins: true, NumberLength);
            packet[NumberAt + NumberLength] = (byte)_next;
            Keys.Seal(packet, NumberAt, NumberLength, _next++);
            return packet;
        }

        /// <summary>What a packet says, or null: it does not open.</summary>
        public int? Receive(byte[] packet)
        {
            if (!Keys.TryOpen(packet, NumberAt, _largest, out long number, out ReadOnlySpan<byte> payload))
                return null;
            Assert.Equal(20, payload.Length);
            Assert.Equal((byte)number, payload[0]);
            _largest = Math.Max(_largest, number);
            return (int)number;
        }

        public void Dispose() => Keys.Dispose();
    }

    private readonly byte[] _one = RandomNumberGenerator.GetBytes(48), _other = RandomNumberGenerator.GetBytes(48);
    private readonly List<End> _ends = [];

    private (End Client, End Server) Connect(long clientUpdatesAfter = long.MaxValue, long serverUpdatesAfter = long.MaxValue)
    {
        var ends = (new End(_one, _other, clientUpdatesAfter), new End(_other, _one, serverUpdatesAfter));
        _ends.AddRange([ends.Item1, ends.Item2]);
        return ends;
    }

    public void Dispose()
    {
        foreach (End end in _ends)
            end.Dispose();
    }

    /// <summary>A packet each way, and the sender hears that it has come.</summary>
    private static void Exchange(End from, End to)
    {
        int? number = to.Receive(from.Send());
        Assert.NotNull(number);
        Assert.NotNull(from.Receive(to.Send()));
        from.Keys.Acknowledge(number.Value);
    }

    [Fact]
    public void Packets_come_and_go()
    {
        (End client, End server) = Connect();
        for (int i = 0; i < 300; i++)
            Exchange(client, server);
    }

    /// <summary>Each key makes two packets: they change all the time, and nothing is lost.</summary>
    [Theory]
    [InlineData(2, long.MaxValue)]
    [InlineData(long.MaxValue, 2)]
    public void Either_end_may_change_the_keys(long client, long server)
    {
        (End one, End other) = Connect(client, server);
        for (int i = 0; i < 100; i++)
        {
            Exchange(one, other);
            Exchange(other, one);
            foreach (End end in (End[])[one, other])
            {
                if (end.Keys.HasToForget)
                    end.Keys.Forget();
            }
        }
    }

    [Fact]
    public void A_packet_that_is_late_opens_by_the_key_of_before()
    {
        (End client, End server) = Connect(clientUpdatesAfter: 3);
        Exchange(client, server);
        byte[] late = client.Send(), later = client.Send();
        Assert.False(server.Keys.HasToForget);
        Assert.Equal(3, server.Receive(client.Send())); // by the next key
        Assert.True(server.Keys.HasToForget);
        Assert.Equal(1, server.Receive(late));
        server.Keys.Forget();
        Assert.Null(server.Receive(later)); // three times as long as a probe after, it is lost
        Exchange(client, server);
    }

    /// <summary>The end that changes goes on opening what the other makes by the key of before, until that has followed.</summary>
    [Fact]
    public void The_other_end_follows_when_it_hears_of_it()
    {
        (End client, End server) = Connect(clientUpdatesAfter: 1);
        Exchange(client, server);
        byte[] changed = client.Send();
        Assert.NotNull(client.Receive(server.Send()));
        Assert.False(client.Keys.HasToForget); // the server may send more of these
        Assert.NotNull(client.Receive(server.Send()));
        Assert.NotNull(server.Receive(changed));
        Assert.NotNull(client.Receive(server.Send()));
        Assert.True(client.Keys.HasToForget);
    }

    /// <summary>6.1: only once the handshake is confirmed.</summary>
    [Fact]
    public void The_keys_do_not_change_before_the_handshake_is_confirmed()
    {
        (End client, End server) = Connect(clientUpdatesAfter: 0);
        client.Keys.IsConfirmed = false;
        Exchange(client, server);
        Exchange(client, server);
        Assert.False(server.Keys.HasToForget);
        client.Keys.IsConfirmed = true;
        Exchange(client, server);
        Assert.True(server.Keys.HasToForget);
    }

    /// <summary>6.1 and 6.5: not again before the other end has shown that it has the keys, nor before it has had the time to forget those of before.</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void The_keys_do_not_change_again_too_soon(bool isHeard, bool hasForgotten, bool changes)
    {
        (End client, End server) = Connect(clientUpdatesAfter: 1);
        Exchange(client, server);
        Assert.Equal(1, server.Receive(client.Send())); // by the second key
        Assert.NotNull(client.Receive(server.Send()));
        server.Keys.Forget();
        if (isHeard)
            client.Keys.Acknowledge(1);
        if (hasForgotten)
            client.Keys.Forget();
        Assert.Equal(2, server.Receive(client.Send()));
        Assert.Equal(changes, server.Keys.HasToForget);
    }

    /// <summary>6.2: a client that has heard nothing by the current keys cannot know that there are others.</summary>
    [Fact]
    public void Keys_that_change_twice_in_a_row_are_an_error()
    {
        (End client, End server) = Connect(clientUpdatesAfter: 1);
        Exchange(client, server);
        Assert.NotNull(server.Receive(client.Send()));
        client.Keys.Acknowledge(1);
        client.Keys.Forget();
        byte[] again = client.Send();
        Assert.Equal(QuicError.KeyUpdate, Assert.Throws<QuicException>(() => server.Receive(again)).Error);
    }

    /// <summary>What was made up does not open, whatever it says of its key, and changes nothing.</summary>
    [Fact]
    public void A_packet_that_was_made_up_changes_nothing()
    {
        (End client, End server) = Connect(clientUpdatesAfter: 20);
        var random = new Random(1);
        for (int i = 0; i < 50; i++)
        {
            Exchange(client, server);
            byte[] packet = client.Send(), changed = (byte[])packet.Clone();
            changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
            Assert.Null(server.Receive(changed));
            var made = new byte[60];
            random.NextBytes(made);
            made[0] = (byte)(0x40 | (made[0] & 0x3F));
            Assert.Null(server.Receive(made));
            Assert.NotNull(server.Receive(packet));
        }
    }
}
