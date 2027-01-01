using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>Whole connections over paths that lose, delay and mix up what they carry: all of it comes, and as fast as the path would have it.</summary>
public sealed class QuicPaths(CnsaIdentity cnsa, ITestOutputHelper output) : IClassFixture<CnsaIdentity>
{
    private static readonly QuicLimits s_limits = new(ConnectionWindow: 1 << 20, StreamWindow: 512 * 1024, OneWayStreamWindow: 64 * 1024, Streams: 100, OneWayStreams: 8, IdleTimeout: 30_000);

    private readonly WatchedCryptography _watched = new(); // no nonce comes twice under a key, though all may be told again (UsesOfKeys)

    private QuicClient NewClient(IPath? at = null, bool marks = false, TlsCryptography? cryptography = null, long updatesAfter = long.MaxValue) =>
        new(cnsa.Identity, s_limits, Parameters(data: 1L << 40, streamData: 1L << 40), at: at, marks: marks, cryptography: cryptography) { UpdatesAfter = updatesAfter };

    /// <summary>What comes on a stream goes back.</summary>
    private static async Task EchoAsync(QuicClient client)
    {
        while (await client.Link.AcceptAsync() is { } stream)
            _ = EchoAsync(new StreamInLane(stream, client.Link.Lane));
    }

    private static async Task EchoAsync(IQuicStream stream)
    {
        while (true)
        {
            ReadOnlyMemory<byte> piece = await stream.ReadAsync();
            await stream.WriteAsync(piece, isLast: stream.IsEnded);
            if (stream.IsEnded)
                break;
        }

        await stream.DisposeAsync();
        stream.Leave(); // another takes its place
    }

    /// <summary>One datagram in ten is lost, both ways, and any overtakes any.</summary>
    [Fact]
    public void A_handshake_comes_through()
    {
        long longest = 0, all = 0;
        const int Count = 60;
        for (int seed = 0; seed < Count; seed++)
        {
            using QuicClient client = NewClient();
            long from = client.Now;
            new QuicPath(client, seed) { Lost = 0.1, Jitter = 10_000, Doubled = 0.05 }.Connect();
            longest = Math.Max(longest, client.Now - from);
            all += client.Now - from;
        }

        output.WriteLine($"{all / Count / 1000} ms in the mean, {longest / 1000} ms at the most");
        Assert.InRange(all / Count, 0, 1_500_000);
    }

    [Theory]
    [InlineData(1, 0.01)]
    [InlineData(2, 0.05)]
    [InlineData(3, 0.05)]
    [InlineData(4, 0.15)]
    [InlineData(5, 0.15)]
    public async Task Streams_come_whole_through_losses(int seed, double lost)
    {
        using QuicClient client = NewClient(cryptography: _watched, updatesAfter: 50);
        var path = new QuicPath(client, seed) { Lost = lost, Jitter = 5_000, Doubled = 0.05, Served = () => Settle(client) };
        path.Connect();
        Task served = EchoAsync(client);
        byte[][] texts = [.. Enumerable.Range(0, 6).Select(static i => QuicClient.Random(200 + 25_000 * i))];
        for (int i = 0; i < texts.Length; i++)
            path.SendStream(4 * i, texts[i]);
        long from = client.Now;
        path.Run(() => Enumerable.Range(0, texts.Length).All(i => client.IsEnded(4 * i)));
        output.WriteLine($"{(client.Now - from) / 1000} ms, {path.Carried} datagrams");
        for (int i = 0; i < texts.Length; i++)
            Assert.Equal(texts[i], client.Sent(4 * i).Bytes);
        Assert.Empty(client.Ends);
        Assert.Empty(_watched.Twice);
        client.Link.Close(0);
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A client that has another address at any moment, while datagrams are lost, late, marked by routers, or sent by somebody else too from where he is: all of it comes, and
    /// nowhere is anything sent to that nothing came from, nor more than may be.
    /// </summary>
    /// <param name="seed">What the chances are drawn from.</param>
    /// <param name="stays">How long it has an address in the mean, in milliseconds.</param>
    /// <param name="lost">The part that is lost.</param>
    /// <param name="stolen">The part that somebody else sends too.</param>
    /// <param name="congested">The part that routers mark.</param>
    [Theory]
    [InlineData(1, 1000, 0, 0, 0)]
    [InlineData(2, 300, 0, 0, 0)]
    [InlineData(3, 300, 0.05, 0, 0)]
    [InlineData(4, 100, 0.02, 0, 0)]
    [InlineData(5, 1000, 0, 0.05, 0)]
    [InlineData(6, 300, 0.02, 0.05, 0)]
    [InlineData(7, 300, 0, 0, 0.05)]
    [InlineData(8, 300, 0.02, 0.02, 0.02)]
    [InlineData(9, 100, 0.05, 0.05, 0.05)]
    public async Task Streams_come_whole_to_a_client_that_moves(int seed, int stays, double lost, double stolen, double congested)
    {
        using QuicClient client = NewClient(new Place("a", 1), marks: congested > 0, _watched, updatesAfter: 50);
        var path = new QuicPath(client, seed)
        {
            Lost = lost, Jitter = 5_000, Doubled = 0.02, Stays = 1000 * stays, Stolen = stolen, Congested = congested, Unmarked = congested > 0 ? 0.3 : 0,
            Served = () => Settle(client),
        };
        path.Connect();
        Task served = EchoAsync(client);
        byte[][] texts = [.. Enumerable.Range(0, 6).Select(static i => QuicClient.Random(200 + 30_000 * i))];
        long from = client.Now;
        for (int i = 0; i < texts.Length; i++)
        {
            path.SendStream(4 * i, texts[i]);
            path.Wait(500_000);
        }

        path.Run(() => Enumerable.Range(0, texts.Length).All(i => client.IsEnded(4 * i)));
        output.WriteLine($"{(client.Now - from) / 1000} ms, {path.Carried} datagrams, {path.Moves} moves");
        for (int i = 0; i < texts.Length; i++)
            Assert.Equal(texts[i], client.Sent(4 * i).Bytes);
        Assert.Empty(client.Ends);
        Assert.Empty(_watched.Twice);
        client.Link.Close(0);
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static void Settle(QuicClient client)
    {
        for (int before = -1; before != client.Wakes; Thread.Sleep(1))
            before = client.Wakes;
    }

    /// <summary>
    /// How much of a path is used, by a response that is large. The rates are in megabits a second, the round trips in milliseconds, and the queue before the narrow place in
    /// parts of what is on its way when the path is full.
    /// </summary>
    [Theory]
    [InlineData(10, 20, 1.0, 3, 0, 0.90)]
    [InlineData(100, 20, 1.0, 12, 0, 0.88)]
    [InlineData(100, 100, 1.0, 25, 0, 0.70)] // the beginning takes a part of it
    [InlineData(100, 20, 0.25, 12, 0, 0.80)]
    [InlineData(1, 60, 2.0, 1, 0, 0.90)]
    [InlineData(1000, 2, 1.0, 20, 0, 0.88)]
    [InlineData(100, 20, 1.0, 12, 0.001, 0.25)] // with such losses there is little more to be had this way (RFC 9438, 5.1)
    public async Task A_path_is_used(int rate, int roundTrip, double queue, int megabytes, double lost, double least)
    {
        using QuicClient client = NewClient();
        double perMicrosecond = rate / 8.0;
        var path = new QuicPath(client, 1) { Delay = 500 * roundTrip, Rate = perMicrosecond, Queue = (int)(queue * perMicrosecond * 1000 * roundTrip), Lost = lost };
        path.Connect();
        path.SendStream(0, [1]);
        path.Wait(2_000 * roundTrip);
        IQuicStream stream = (await client.Link.AcceptAsync())!;
        long from = client.Now;
        int before = path.Carried;
        ValueTask written = stream.WriteAsync(new byte[megabytes * 1_000_000], isLast: true);
        path.Run(() => client.IsEnded(0));
        double used = megabytes * 1_000_000 / perMicrosecond / (client.Now - from);
        output.WriteLine($"{used:P1} of {rate} Mb/s, {100.0 * path.Dropped / (path.Carried - before):F2} % dropped");
        Assert.InRange(used, least, 1);
        client.AcknowledgeAll();
        await written;
    }
}
