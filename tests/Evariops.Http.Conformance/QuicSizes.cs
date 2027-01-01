using System.Buffers;
using System.Net;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Tls;
using Evariops.IO.Rings.Network;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>How large the datagrams of a connection are: as large as the path takes, which the server finds out, and nobody waits for (RFC 9000, 14; RFC 8899).</summary>
public sealed class QuicSizes(CnsaIdentity cnsa, ITestOutputHelper output) : IClassFixture<CnsaIdentity>
{
    private const int MostPayload = 3; // the parameter by which a client says what it has room for

    private static readonly QuicLimits s_limits = new(ConnectionWindow: 1 << 20, StreamWindow: 512 * 1024, OneWayStreamWindow: 64 * 1024, Streams: 100, OneWayStreams: 8, IdleTimeout: 30_000);

    private QuicClient NewClient(int carries, IPath? at = null, long? mostPayload = null, bool marks = false) =>
        new(cnsa.Identity, s_limits, [.. Parameters(data: 1L << 40, streamData: 1L << 40), .. mostPayload is { } most ? Parameter(MostPayload, Number(most)) : []], at: at, marks: marks) { Carries = carries, HasRoom = true };

    /// <summary>A response of so many bytes, over a path that takes that much at a time.</summary>
    private static async Task<(byte[] Sent, ValueTask Written)> RespondAsync(QuicClient client, QuicPath path, int bytes, long id = 0)
    {
        path.SendStream(id, [1]);
        path.Wait(100_000);
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        byte[] sent = QuicClient.Random(bytes);
        return (sent, stream.WriteAsync(sent, isLast: true));
    }

    /// <summary>The frames that hold bytes of the stream came once each: none of what was lost held any.</summary>
    private static void CameOnce(QuicClient client, long id = 0)
    {
        long[] starts = [.. client.Heard.Where(h => h.Type is >= 8 and < 16 && h.Numbers[0] == id).Select(static h => h.Numbers[1])];
        Assert.Equal(starts.Length, starts.Distinct().Count());
    }

    [Theory]
    [InlineData(1_200, 1_200, 9)]
    [InlineData(1_280, 1_232, 6)]
    [InlineData(1_400, 1_372, 6)]
    [InlineData(1_472, 1_452, 2)]
    [InlineData(8_972, 8_952, 1)]
    [InlineData(65_507, 16_200, 0)]
    public async Task Datagrams_are_as_large_as_the_path_takes(int carries, int found, int lost)
    {
        using QuicClient client = NewClient(carries);
        var path = new QuicPath(client, 1) { Rate = 2, Queue = 100_000 };
        path.Connect();
        Assert.Equal(1_200, path.Largest);
        (byte[] sent, ValueTask written) = await RespondAsync(client, path, 2_000_000);
        path.Run(() => client.IsEnded(0));
        Assert.Equal(sent, client.Sent(0).Bytes);
        CameOnce(client);
        output.WriteLine($"{path.Carried} datagrams, {path.TooLarge} of them too large");
        Assert.Equal((lost, found), (path.TooLarge, client.Link.DatagramSize));
        Assert.InRange(path.Carried, 2_000_000 / found, 2_000_000 / found * 1.1 + 400);
        path.Wait(100_000);
        await written;
    }

    /// <summary>18.2: what a client has no room for is not sent, nor tried.</summary>
    [Theory]
    [InlineData(1_200, 1_200)]
    [InlineData(1_400, 1_372)]
    [InlineData(1_472, 1_452)]
    [InlineData(65_527, 16_200)]
    public async Task A_client_has_room_for_so_much(int mostPayload, int found)
    {
        using QuicClient client = NewClient(65_507, mostPayload: mostPayload);
        var path = new QuicPath(client, 1);
        path.Connect();
        (byte[] sent, ValueTask written) = await RespondAsync(client, path, 500_000);
        path.Run(() => client.IsEnded(0));
        Assert.Equal(sent, client.Sent(0).Bytes);
        Assert.Equal(found, path.Largest);
        path.Wait(100_000);
        await written;
    }

    /// <summary>Most responses have left before it is worth to ask.</summary>
    [Fact]
    public async Task A_client_that_is_sent_little_gets_nothing_else()
    {
        using QuicClient client = NewClient(65_507);
        var path = new QuicPath(client, 1);
        path.Connect();
        for (int i = 0; i < 20; i++)
        {
            (byte[] sent, ValueTask written) = await RespondAsync(client, path, 1_000, id: 4 * i);
            await written;
            path.Run(() => client.IsEnded(4 * i));
            Assert.Equal(sent, client.Sent(4 * i).Bytes);
        }

        Assert.Equal(1_200, path.Largest);
    }

    /// <summary>A packet that finds out something holds nothing that is to be told again, and its datagram says nothing to routers.</summary>
    [Fact]
    public async Task What_finds_out_holds_nothing_else()
    {
        using QuicClient client = NewClient(65_507, marks: true).Connect();
        client.HearAll();
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        ValueTask written = stream.WriteAsync(new byte[200_000], isLast: true);
        client.HearAll();
        int first = client.Datagrams.FindIndex(static l => l > 1_200), second = client.Datagrams.FindIndex(static l => l > 1_452);
        Assert.Equal((1_452, 16_200), (client.Datagrams[first], client.Datagrams[second]));
        Assert.Equal((Mark.None, Mark.None, Mark.Capable), (client.Said[first], client.Said[second], client.Said[second + 1]));
        Assert.Equal(2, client.Heard.Count(static h => h.Type == FrameType.Ping));
        Assert.Equal(200_000, client.Sent(0).Bytes.Length);
        CameOnce(client);
        await written;
    }

    /// <summary>RFC 8899, 4.3: the way changes, and takes less than it did: the response goes on by smaller ones.</summary>
    [Theory]
    [InlineData(16_200, 1_452)]
    [InlineData(16_200, 1_200)]
    [InlineData(1_452, 1_400)]
    [InlineData(1_452, 1_200)]
    public async Task A_path_may_take_less_than_before(int before, int after)
    {
        using QuicClient client = NewClient(before);
        var path = new QuicPath(client, 1) { Rate = 10, Queue = 400_000 };
        path.Connect();
        (byte[] sent, ValueTask written) = await RespondAsync(client, path, 3_000_000);
        path.Run(() => client.Taken(0) > 1_500_000);
        Assert.Equal(before, client.Link.DatagramSize);
        client.Carries = after;
        long from = client.Now;
        path.Run(() => client.Link.DatagramSize <= after);
        output.WriteLine($"found out after {(client.Now - from) / 1000} ms");
        Assert.InRange(client.Now - from, 0, 2_000_000);
        path.Run(() => client.IsEnded(0));
        Assert.Equal(sent, client.Sent(0).Bytes);
        output.WriteLine($"and over after {(client.Now - from) / 1000} ms, by {client.Link.DatagramSize} bytes");
        Assert.InRange(client.Now - from, 0, 4_000_000);
        path.Wait(100_000);
        await written;
    }

    /// <summary>A port that cuts what leaves together as the kernel does, and gives it to the client.</summary>
    private sealed class Port(QuicClient client) : UdpPort
    {
        public List<(int Length, int Size, UdpPeer To, Mark Mark)> Sent { get; } = [];

        public override bool CanMark => true;

        protected override IMemoryOwner<byte>? KeepAll() => null; // nothing comes by it

        public override void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None)
        {
            Assert.InRange(length, 1, MostTogether);
            Assert.InRange(size, 1_200, PathSize.Most);
            Sent.Add((length, size, to, mark));
            using (room)
            {
                for (int at = 0; at < length; at += size)
                {
                    byte[] datagram = room.Memory[at..Math.Min(length, at + size)].ToArray();
                    if (datagram.Length <= client.Carries && to.Equals(client.At))
                        client.Take(datagram, mark);
                }
            }
        }

        public override void Send(ReadOnlySpan<byte> datagram, UdpPeer to) => throw new NotSupportedException();
    }

    private static UdpPeer Peer(int port) => new(new RingDatagramPath(new IPEndPoint(IPAddress.Loopback, port).Serialize()));

    /// <summary>What leaves together has one size, one mark and one place to go to, whatever is found out and wherever the client goes meanwhile.</summary>
    [Theory]
    [InlineData(1_200, 64_800)]
    [InlineData(1_472, 63_888)]
    [InlineData(8_972, 62_664)]
    [InlineData(65_507, 64_800)]
    public async Task Datagrams_of_one_size_leave_together(int carries, int together)
    {
        UdpPeer first = Peer(1), second = Peer(2);
        using QuicClient client = NewClient(carries, first, marks: true).Connect();
        var port = new Port(client);
        int answered = 0;
        void Go()
        {
            client.Now += Trip;
            for (bool isAll = false; !isAll;)
                isAll = QuicConnection.SendNext(client.Link, port, (UdpPeer)client.At!, client.Now, out _);
            foreach (Heard asked in client.Heard.Skip(answered).Where(static h => h.Type == FrameType.PathChallenge))
                client.Send(client.Packet(Application, [FrameType.PathResponse, .. asked.Bytes], length: 1200));
            answered = client.Heard.Count;
            client.Send(client.Packet(Application, client.Acknowledgment(Application)));
        }

        Go();
        client.Send(client.Packet(Application, Stream(0, 0, [1], isLast: true)));
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        byte[] sent = QuicClient.Random(3_000_000);
        ValueTask written = stream.WriteAsync(sent, isLast: true);
        for (int i = 0; i < 1_000 && !client.IsEnded(0); i++)
        {
            if (client.Taken(0) > 300_000)
                client.At = second;
            Go();
        }

        Assert.Equal(sent, client.Sent(0).Bytes);
        Assert.Equal([first, second], port.Sent.Select(static s => s.To).Distinct());
        Assert.Equal(together, port.Sent.Where(s => s.Size == client.Link.DatagramSize).Max(static s => s.Length));
        output.WriteLine($"{port.Sent.Count} calls");
        Assert.All(port.Sent, s => Assert.True(s.Size <= carries || s.Length == s.Size, $"{s}")); // what finds out goes alone
        Assert.InRange(port.Sent.Count(s => s.Length < s.Size), 0, port.Sent.Count / 2);
        Go();
        await written;
    }

    /// <summary>A datagram that has room for no more, and not enough for the next frame, is filled all the same: those that follow it leave with it then, by one call.</summary>
    [Fact]
    public async Task What_is_followed_is_full()
    {
        UdpPeer peer = Peer(1);
        var random = new Random(3);
        using QuicClient client = NewClient(1_200, peer, mostPayload: 1_200).Connect();
        client.HearAll();
        for (int round = 0; round < 50; round++)
        {
            const int Together = 60;
            long first = 4L * Together * round;
            client.Send(client.Packet(Application, [.. Enumerable.Range(0, Together).SelectMany(i => Stream(first + 4 * i, 0, [], isLast: true))]));
            for (int i = 0; i < Together; i++)
            {
                IQuicStream stream = (await client.Link.AcceptAsync())!;
                await stream.WriteAsync(new byte[20 + random.Next(100)], isLast: true);
                await stream.DisposeAsync();
                stream.Leave();
            }

            var port = new Port(client);
            while (!QuicConnection.SendNext(client.Link, port, peer, client.Now, out _))
            {
            }

            Assert.Single(port.Sent);
            Assert.InRange(port.Sent[0].Length, 4_000, 8_000);
            Assert.All(Enumerable.Range(0, Together), i => Assert.True(client.IsEnded(first + 4 * i)));
            client.Now += Trip;
            client.AcknowledgeAll();
        }
    }

    /// <summary>By chance, some are lost, large and small: that does not have the server take the path for a narrow one, nor for a wide one.</summary>
    [Theory]
    [InlineData(1, 0.02, 1_472, 1_452)]
    [InlineData(2, 0.02, 1_472, 1_452)]
    [InlineData(3, 0.05, 1_472, 1_452)]
    [InlineData(4, 0.05, 1_400, 1_372)]
    [InlineData(5, 0.02, 65_507, 1_452)] // the largest may have been lost by chance too
    public async Task Losses_by_chance_say_little(int seed, double lost, int carries, int least)
    {
        using QuicClient client = NewClient(carries);
        var path = new QuicPath(client, seed) { Lost = lost, Jitter = 5_000 };
        path.Connect();
        (byte[] sent, ValueTask written) = await RespondAsync(client, path, 1_000_000);
        path.Run(() => client.IsEnded(0), most: 120_000_000);
        Assert.Equal(sent, client.Sent(0).Bytes);
        Assert.InRange(client.Link.DatagramSize, least, carries);
        path.Wait(500_000);
        await written;
    }

    /// <summary>9.4: nothing is known of the way to another host: it begins again. Another port alone is the same way, and is sent small ones until the client has shown that it is there.</summary>
    [Theory]
    [InlineData("a", 2, 16_200)]
    [InlineData("b", 1, 1_200)]
    public async Task A_client_that_moves_has_another_path(string host, int port, int after)
    {
        using QuicClient client = NewClient(65_507, new Place("a", 1));
        var path = new QuicPath(client, 1);
        path.Connect();
        (byte[] sent, ValueTask written) = await RespondAsync(client, path, 300_000);
        path.Run(() => client.IsEnded(0));
        path.Wait(200_000);
        await written;
        Assert.Equal(16_200, client.Link.DatagramSize);
        client.At = new Place(host, port);
        path.Largest = 0;
        path.Send(Application, [FrameType.Ping]);
        path.Run(() => client.At.Equals(client.Link.Path));
        Assert.Equal(1_200, client.Link.DatagramSize);
        path.Wait(200_000);
        Assert.Equal(after, client.Link.DatagramSize);
        Assert.InRange(path.Largest, 0, 1_200);
        (sent, written) = await RespondAsync(client, path, 300_000, id: 4);
        path.Run(() => client.IsEnded(4));
        Assert.Equal(sent, client.Sent(4).Bytes);
        Assert.Equal(16_200, client.Link.DatagramSize);
        path.Wait(200_000);
        await written;
    }
}
