using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>An object serves one stream after the other (RFC 9000, 2 to 4): what is said of one is never taken for the next, however late it comes.</summary>
public sealed class QuicStreams(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private static readonly byte[] s_wide = Parameters(data: 100_000_000, streamData: 1_000_000);

    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    private QuicClient Connect(QuicLimits? limits = null)
    {
        QuicClient client = new QuicClient(cnsa.Identity, limits, s_wide).Connect();
        _clients.Add(client);
        client.HearAll();
        client.Heard.Clear();
        return client;
    }

    private static async Task<IQuicStream> AcceptAsync(QuicClient client) =>
        (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!;

    /// <summary>A request of one byte and its response of so many, that leaves and is not acknowledged yet.</summary>
    private static async Task<(IQuicStream Stream, byte[] Sent)> ServeAsync(QuicClient client, long id, int length)
    {
        client.Say(QuicClient.Stream(id, 0, [(byte)id], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        Assert.Equal(id, stream.Id);
        Assert.Equal([(byte)id], (await stream.ReadAsync()).ToArray());
        Assert.True(stream.IsEnded);
        byte[] sent = QuicClient.Random(length);
        await stream.WriteAsync(sent, isLast: true);
        await stream.DisposeAsync();
        return (stream, sent);
    }

    /// <summary>One object is enough for requests that come one after the other, and nothing of one is in the next.</summary>
    [Fact]
    public async Task One_serves_after_the_other()
    {
        QuicClient client = Connect();
        IQuicStream? first = null;
        for (int i = 0; i < 100; i++)
        {
            (IQuicStream stream, byte[] sent) = await ServeAsync(client, 4 * i, 1 + 97 * i);
            first ??= stream;
            Assert.Same(first, stream);
            Assert.False(stream.ClientLeft.IsCancellationRequested);
            stream.Leave();
            client.HearAll();
            Assert.Equal(sent, client.Sent(4 * i).Bytes);
            Assert.True(client.IsEnded(4 * i));
        }

        Assert.Empty(client.Ends);
    }

    /// <summary>The bytes of a response are lost, and its end comes, by a packet of its own: the client has them in the end, whether another request began meanwhile or not.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task What_is_lost_before_the_end_is_sent_again(bool servedBefore, bool anotherBegins)
    {
        const int Length = 100;
        QuicClient client = Connect();
        long id = 0;
        if (servedBefore)
        {
            (IQuicStream before, _) = await ServeAsync(client, id, Length); // as long as the next
            before.Leave();
            client.HearAll();
            id += 4;
        }

        int lost = client.Datagrams.Count;
        client.IsLost = at => at == lost;
        client.Say(QuicClient.Stream(id, 0, [1], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        await stream.ReadAsync();
        byte[] sent = QuicClient.Random(Length);
        await stream.WriteAsync(sent, isLast: false);
        client.Hear();
        Assert.Equal(lost + 1, client.Datagrams.Count);
        await stream.WriteAsync(Array.Empty<byte>(), isLast: true);
        await stream.DisposeAsync();
        stream.Leave();
        client.Hear();
        client.Say(client.Acknowledgment(Application)); // of the end
        if (anotherBegins)
            await ServeAsync(client, id + 4, Length);
        for (int i = 0; i < 20 && !client.IsEnded(id); i++)
        {
            client.Now = Math.Max(client.Now + Trip, Math.Min(client.Link.LookAt, client.Now + 1_000_000));
            client.AcknowledgeAll();
        }

        Assert.True(client.IsEnded(id));
        Assert.Equal(sent, client.Sent(id).Bytes);
        Assert.Empty(client.Ends);
    }

    /// <summary>A stream that came in a thousand pieces, the last first, has memory for as many: it is not kept for another, or a client would have the server hold that of all its streams, and nobody count it.</summary>
    [Fact]
    public async Task One_that_had_much_to_remember_is_not_kept()
    {
        const int Pieces = 900, Together = 100;
        QuicClient client = Connect();
        for (int from = 0; from < Pieces; from += Together)
            client.Say([.. Enumerable.Range(from, Together).SelectMany(static i => QuicClient.Stream(0, 2 * i + 1, [1]))]);
        client.Say(QuicClient.Stream(0, 0, new byte[1000]));
        client.Say(QuicClient.Stream(0, 1000, new byte[2 * Pieces - 1000], isLast: true));
        IQuicStream stream = await AcceptAsync(client);
        while (!stream.IsEnded)
            await stream.ReadAsync();
        await stream.WriteAsync(new byte[] { 1 }, isLast: true);
        await stream.DisposeAsync();
        stream.Leave();
        client.HearAll();
        (IQuicStream second, _) = await ServeAsync(client, 4, 1);
        Assert.NotSame(stream, second);
        second.Leave();
        client.HearAll();
        (IQuicStream third, _) = await ServeAsync(client, 8, 1);
        Assert.Same(second, third);
    }

    /// <summary>Whoever serves a stream may still call it once the client has all of it: it is no other before he has left it, nor before the client has all.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task It_serves_no_other_before_it_is_over(bool isLeft, bool isAcknowledged)
    {
        QuicClient client = Connect();
        (IQuicStream stream, _) = await ServeAsync(client, 0, 100);
        if (isLeft)
            stream.Leave();
        if (isAcknowledged)
            client.HearAll();
        (IQuicStream second, _) = await ServeAsync(client, 4, 100);
        Assert.NotSame(stream, second);
        if (!isLeft)
            stream.Leave();
        client.HearAll();
        (IQuicStream third, _) = await ServeAsync(client, 8, 100);
        Assert.Same(stream, third);
    }

    /// <summary>However a stream ended, the next one begins as any does.</summary>
    [Theory]
    [InlineData("it gives up")]
    [InlineData("it reads no more")]
    [InlineData("the server gives up")]
    [InlineData("nobody has read it")]
    [InlineData("it was never answered")]
    public async Task What_ended_one_is_not_of_the_next(string how)
    {
        QuicClient client = Connect();
        for (int i = 0; i < 5; i++)
        {
            long id = 8 * i;
            client.Say(QuicClient.Stream(id, 0, new byte[500], isLast: how is "nobody has read it" or "it was never answered"));
            IQuicStream stream = await AcceptAsync(client);
            CancellationToken left = stream.ClientLeft;
            switch (how)
            {
                case "it gives up":
                    client.Say(Frame(FrameType.ResetStream, id, 0x10C, 1000));
                    break;
                case "it reads no more":
                    await stream.WriteAsync(new byte[5000], isLast: false);
                    client.Say([.. Frame(FrameType.StopSending, id, 0x10C), .. QuicClient.Stream(id, 500, [], isLast: true)]);
                    break;
                case "the server gives up":
                    stream.AbortRead(1);
                    stream.AbortWrite(2);
                    client.Say(Frame(FrameType.ResetStream, id, 0x10C, 500));
                    break;
                case "nobody has read it":
                    await stream.WriteAsync(new byte[100], isLast: true);
                    break;
            }

            await stream.DisposeAsync();
            stream.Leave();
            client.HearAll();
            Assert.Equal(how is "it gives up" or "it reads no more" or "the server gives up" or "it was never answered", left.IsCancellationRequested);
            (IQuicStream next, byte[] sent) = await ServeAsync(client, id + 4, 3000);
            Assert.Same(stream, next);
            next.Leave();
            client.HearAll();
            Assert.Equal(sent, client.Sent(id + 4).Bytes);
            Assert.True(client.IsEnded(id + 4));
            Assert.Empty(client.Ends);
        }
    }

    /// <summary>
    /// 13.3: what a packet held was told again by another, and the client has that one: the stream is over, and its object that of the next. Then the first packet comes, or is taken for lost, and what it held says nothing of what
    /// the next stream sends.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_packet_that_is_late_says_nothing_of_the_next(bool comes)
    {
        QuicClient client = Connect();
        (IQuicStream stream, byte[] sent) = await ServeAsync(client, 0, 300);
        stream.Leave();
        long late = LoseNext(client);
        client.Now = client.Link.LookAt;
        client.Hear(); // it is told again, for nothing was heard of it
        Assert.Equal(sent, client.Sent(0).Bytes);
        long last = client.Numbers[Application][^1];
        client.Now += 5_000_000; // it takes so long that the first may still be on its way
        client.Say(Frame(FrameType.Ack, last, 0, 0, last - late - 1)); // it has all but that one

        (IQuicStream next, sent) = await ServeAsync(client, 4, 300);
        Assert.Same(stream, next);
        next.Leave();
        client.Heard.Clear();
        if (comes)
        {
            LoseNext(client);
            client.Say(Frame(FrameType.Ack, late, 0, 0, 0));
            Assert.False(client.IsEnded(4));
        }
        else
        {
            client.Hear(); // and is asked nothing of it before the first is given up
        }

        for (int i = 0; i == 0 || (i < 10 && !client.IsEnded(4)); i++)
        {
            client.Now = Math.Max(client.Now, client.Link.LookAt);
            client.Hear();
        }

        client.HearAll();
        Assert.Equal(sent, client.Sent(4).Bytes); // what was lost of it was told again, for nobody has said that it came
        Assert.True(client.IsEnded(4));
        Assert.Single(client.Heard, static h => h.Type is >= 8 and < 16 && h.Numbers[0] == 4); // once
        Assert.DoesNotContain(client.Heard, static h => h.Type is >= 8 and < 16 && h.Numbers[0] == 0);
    }

    /// <summary>The next packet does not come. Gives its number.</summary>
    private static long LoseNext(QuicClient client)
    {
        int next = client.Datagrams.Count;
        client.IsLost = at => at == next;
        client.Hear();
        Assert.Equal(next + 1, client.Datagrams.Count);
        return client.Numbers[Application][^1] + 1;
    }

    /// <summary>Whoever waits for what came goes on by the thread that received it, where that is asked for: once it is done with the datagrams, and before it goes on itself.</summary>
    [Fact]
    public async Task What_came_is_served_when_it_is_said()
    {
        QuicClient client = Connect();
        int here = Environment.CurrentManagedThreadId, acceptedBy = 0, readBy = 0;
        IQuicStream? stream = null;
        async Task ServeAsync()
        {
            stream = await client.Link.AcceptAsync().ConfigureAwait(false);
            acceptedBy = Environment.CurrentManagedThreadId;
            await stream!.ReadAsync().ConfigureAwait(false);
            await stream.ReadAsync().ConfigureAwait(false);
            readBy = Environment.CurrentManagedThreadId;
        }

        Task served = ServeAsync();
        client.Link.Receive(client.Packet(Application, QuicClient.Stream(0, 0, [1])), client.Now, holdsBack: true);
        Assert.True(client.Link.HoldsBack);
        Assert.Null(stream);
        client.Link.GoOn();
        Assert.Equal((here, 0, false), (acceptedBy, readBy, client.Link.HoldsBack));
        client.Link.Receive(client.Packet(Application, QuicClient.Stream(0, 1, [2])), client.Now, holdsBack: true);
        client.Link.Receive(client.Packet(Application, QuicClient.Stream(0, 2, [3], isLast: true)), client.Now, holdsBack: true);
        Assert.Equal(0, readBy);
        client.Link.GoOn();
        Assert.Equal(here, readBy);
        await served;

        // Else another thread does, and nobody has to say so
        Task<IQuicStream?> next = client.Link.AcceptAsync().AsTask();
        client.Link.Receive(client.Packet(Application, QuicClient.Stream(4, 0, [1])), client.Now);
        Assert.Equal(4, (await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!.Id);
        Assert.False(client.Link.HoldsBack);
    }

    /// <summary>Who is held back is not lost when the connection ends meanwhile, nor told twice.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Who_is_held_back_goes_on_when_the_connection_ends(bool byClient)
    {
        QuicClient client = Connect();
        Task<IQuicStream?> accepted = client.Link.AcceptAsync().AsTask();
        client.Link.Receive(client.Packet(Application, QuicClient.Stream(0, 0, [1])), client.Now, holdsBack: true);
        if (byClient)
            client.Link.Receive(client.Packet(Application, Frame(FrameType.CloseByApplication, 0, 0)), client.Now, holdsBack: true);
        else
            await client.Link.CloseAsync(0);
        Assert.False(accepted.IsCompleted);
        client.Link.GoOn();
        Assert.Null(await accepted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private sealed class Watch(IQuicConnection connection, CancellationToken stopping) : ConnectionWatch(stopping)
    {
        protected internal override void Abort(string reason) => connection.CloseAsync((long)Http3Error.None);
    }

    /// <summary>What is made for a request is for the collector to find: a small object for each, and a server under load spends its time there.</summary>
    [Fact]
    public async Task A_request_makes_no_object()
    {
        const int Together = 20, Rounds = 200;
        var made = new List<(int Thread, long Made)>(Together);
        Router router = new Router().MapGet("/", exchange =>
        {
            lock (made)
                made.Add((Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread()));
            exchange.Response.Send("text/plain"u8, "Hello, World!"u8);
        });
        QuicClient client = Connect(new QuicLimits(1 << 20, 512 * 1024, 64 * 1024, Http3Connection.MostRequests, Http3Connection.MostOthers, 30_000));
        using var stopping = new CancellationTokenSource();
        Task served = new Http3Connection(client.Link, router, new Watch(client.Link, stopping.Token)).RunAsync();
        client.Say(QuicClient.Stream(2, 0, [0, .. Http3Client.Frame(Http3Client.Settings)]));
        byte[] head = Http3Client.Frame(Http3Client.Headers, [0, 0, 0xC0 | 17, 0xC0 | 23, 0x50, 1, (byte)'a', 0xC0 | 1]), room = new byte[1200];
        long taken = long.MaxValue, served1 = long.MaxValue, left = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            made.Clear();
            byte[] asked = client.Packet(Application, [.. Enumerable.Range(0, Together).SelectMany(i => QuicClient.Stream(4 * (round * Together + i), 0, head, isLast: true))]);
            long before = GC.GetAllocatedBytesForCurrentThread();
            client.Link.Receive(asked, client.Now);
            taken = Math.Min(taken, GC.GetAllocatedBytesForCurrentThread() - before);
            for (int i = 0; i < 5000 && !client.IsEnded(4 * (round * Together + Together - 1)); i++)
            {
                await Task.Delay(i == 0 ? 0 : 1, TestContext.Current.CancellationToken);
                int length;
                do
                {
                    before = GC.GetAllocatedBytesForCurrentThread();
                    length = client.Link.Write(room, client.Now, out _, out _);
                    if (length > 1000)
                        left = Math.Min(left, GC.GetAllocatedBytesForCurrentThread() - before);
                    if (length > 0)
                        client.Take(room[..length]);
                }
                while (length > 0);
            }

            if (made.Count == Together && made.TrueForAll(m => m.Thread == made[0].Thread))
                served1 = Math.Min(served1, made[^1].Made - made[0].Made);
            byte[] acknowledged = client.Packet(Application, client.Acknowledgment(Application));
            before = GC.GetAllocatedBytesForCurrentThread();
            client.Link.Receive(acknowledged, client.Now += Trip);
            taken = Math.Min(taken, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal((0, 0, 0), (taken, served1, left));
        await client.Link.CloseAsync(0);
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
