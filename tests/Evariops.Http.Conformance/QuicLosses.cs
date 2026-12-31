using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>What the server does about packets that do not come, and about time that goes by (RFC 9002; RFC 9000, 8.1, 10 and 13.3), packet by packet.</summary>
public sealed class QuicLosses(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private const int Second = 1_000_000;

    private static readonly byte[] s_wide = Parameters(data: 100_000_000, streamData: 100_000_000);

    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    /// <summary>A client whose handshake is over, and that has all that the server has sent.</summary>
    private QuicClient Connect(QuicLimits? limits = null, byte[]? parameters = null)
    {
        QuicClient client = Client(limits, parameters).Connect();
        client.HearAll();
        client.Heard.Clear();
        return client;
    }

    private QuicClient Client(QuicLimits? limits = null, byte[]? parameters = null)
    {
        var client = new QuicClient(cnsa.Identity, limits, parameters ?? s_wide);
        _clients.Add(client);
        return client;
    }

    private static async Task<IQuicStream> BeginAsync(QuicClient client, long id = 0, bool isLast = true)
    {
        client.Say(Stream(id, 0, [1], isLast));
        return (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!;
    }

    /// <summary>The next datagrams, so many of them, do not come.</summary>
    private static void Lose(QuicClient client, int count = 1)
    {
        int first = client.Datagrams.Count;
        client.IsLost = at => at >= first && at < first + count;
    }

    /// <summary>Lets the time go by up to when the server wants to be asked, and hears what it says then.</summary>
    private static long Wait(QuicClient client)
    {
        long before = client.Now;
        client.Now = Math.Max(client.Now, client.Link.LookAt);
        client.Hear();
        return client.Now - before;
    }

    private static int[] Offsets(QuicClient client, long id = 0) => [.. client.Heard.Where(h => h.Type is >= 8 and < 16 && h.Numbers[0] == id).Select(static h => (int)h.Numbers[1])];

    /// <summary>Writes pieces of 100 bytes, each in a packet of its own.</summary>
    private static async Task WriteAsync(QuicClient client, IQuicStream stream, int count, bool isLast = false)
    {
        for (int i = 0; i < count; i++)
        {
            await stream.WriteAsync(new byte[100], isLast && i == count - 1);
            client.Hear();
        }
    }

    // ---- How long a round trip takes ------------------------------------------------------------------------------------

    /// <summary>5.3 and RFC 9000, 18.2: the client says how long it kept an acknowledgment, in units that it has chosen: that is not of the path.</summary>
    [Theory]
    [InlineData(null, 3)]
    [InlineData(0, 0)]
    [InlineData(10, 10)]
    public async Task The_time_that_the_client_waits_is_not_that_of_the_path(int? told, int exponent)
    {
        QuicClient client = Connect(parameters: told is null ? s_wide : [.. s_wide, .. Parameter(10, (byte)told)]);
        IQuicStream stream = await BeginAsync(client);
        for (int i = 0; i < 30; i++)
        {
            await WriteAsync(client, stream, 1);
            client.Now += Trip + 20_000;
            long largest = client.Numbers[Application][^1];
            client.Say(Frame(FrameType.Ack, largest, 20_000 >> exponent, 0, largest));
        }

        await WriteAsync(client, stream, 1);
        Assert.InRange(Wait(client), Trip + 25_000, Trip + 25_000 + 5_000);
    }

    // ---- What is lost -----------------------------------------------------------------------------------------------

    /// <summary>6.1.1: three packets that come behind one, and it is lost. It is told again at once.</summary>
    [Fact]
    public async Task A_packet_that_others_overtake_is_lost()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        Lose(client);
        await WriteAsync(client, stream, 2);
        client.AcknowledgeAll();
        await WriteAsync(client, stream, 1);
        client.AcknowledgeAll();
        Assert.Equal([100, 200], Offsets(client));
        await WriteAsync(client, stream, 1);
        client.AcknowledgeAll();
        Assert.Equal([100, 200, 300, 0], Offsets(client));
        client.HearAll();
        Assert.Equal([100, 200, 300, 0], Offsets(client)); // once
        Assert.Equal(400, client.Sent(0).Bytes.Length);
    }

    /// <summary>6.1.2: or one, and an eighth more than a round trip.</summary>
    [Fact]
    public async Task A_packet_that_is_late_is_lost()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        Lose(client);
        await WriteAsync(client, stream, 2, isLast: true);
        long sentAt = client.Now;
        client.Now += Trip;
        client.AcknowledgeAll();
        Assert.Equal([100], Offsets(client));
        Wait(client);
        Assert.InRange(client.Now - sentAt, Trip * 9 / 8, Trip * 9 / 8 + 200);
        Assert.Equal([100, 0], Offsets(client));
        Assert.True(client.Sent(0).IsEnded);
    }

    /// <summary>A packet that was only late has come, and what it held too: it is not sent again, nor missed.</summary>
    [Fact]
    public async Task A_packet_that_was_late_comes()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        await WriteAsync(client, stream, 3, isLast: true);
        long last = client.Numbers[Application][^1];
        Wait(client);
        Assert.Equal([0, 100, 200, 0, 100], Offsets(client));
        client.Say(Ack(last));
        Wait(client);
        Assert.Equal([0, 100, 200, 0, 100], Offsets(client));
        await stream.DisposeAsync();
        client.Hear();
        Assert.DoesNotContain(client.Heard, static h => h.Type == FrameType.ResetStream);
    }

    /// <summary>6.2: when nothing is heard of the last packets, the client is asked, and told again what they said; and then half as often each time.</summary>
    [Fact]
    public async Task The_client_is_asked_when_it_says_nothing()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        client.HearAll();
        Lose(client, 5);
        await WriteAsync(client, stream, 3, isLast: true);
        long first = Wait(client);
        Assert.InRange(first, Trip + 25_000, 4 * Trip + 25_000); // the round trip and what may be more than that, and the time that the client may wait
        Assert.Empty(Offsets(client)); // two were lost too: there are no more at a time
        Assert.Equal(2 * first, Wait(client));
        Assert.Equal([0, 100], Offsets(client));
        Assert.Equal(4 * first, Wait(client));
        Assert.Equal([0, 100, 0, 100], Offsets(client));
        client.AcknowledgeAll(); // of what was sent last: the third is lost for sure
        Assert.True(client.Sent(0).IsEnded);
        Assert.Equal([0, 100, 0, 100, 200], Offsets(client));
        client.Heard.Clear();
        client.HearAll();
        Assert.Empty(client.Heard);

        // It is there again, and is waited for as at first
        await (await BeginAsync(client, 4)).WriteAsync(new byte[1], isLast: true);
        Lose(client);
        client.Hear();
        Assert.InRange(Wait(client), Trip + 25_000, first + 10_000);
    }

    /// <summary>6.2.4: when there is nothing to tell again, it is only asked.</summary>
    [Fact]
    public void The_client_is_asked_though_there_is_nothing_to_tell()
    {
        QuicClient client = Connect();
        client.IsLost = static _ => true;
        for (int i = 0; i < 100; i++) // so many that the server wants to know whether its acknowledgments come
            client.Say(FrameType.Ping);
        client.IsLost = static _ => false;
        Wait(client);
        Assert.Equal([FrameType.Ping, FrameType.Ping], client.Heard.Where(static h => h.Type != FrameType.Ack).Select(static h => h.Type));
    }

    private static readonly Dictionary<string, (byte Type, Func<QuicClient, IQuicStream, Task> Does)> s_told = new()
    {
        ["bytes, and their end"] = (FrameType.Stream | 7, static (_, s) => s.WriteAsync(new byte[10], isLast: true).AsTask()),
        ["an end alone"] = (FrameType.Stream | 7, static async (c, s) =>
        {
            Func<int, bool> isLost = c.IsLost;
            c.IsLost = static _ => false;
            await s.WriteAsync(new byte[10], isLast: false);
            c.Hear();
            int first = c.Datagrams.Count;
            c.IsLost = at => at == first;
            await s.WriteAsync(default, isLast: true);
        }),
        ["the end of a stream that is given up"] = (FrameType.ResetStream, static (_, s) => Do(() => s.AbortWrite(5))),
        ["that nothing more is read"] = (FrameType.StopSending, static (_, s) => Do(() => s.AbortRead(5))),
        ["room on a stream"] = (FrameType.MaxStreamData, static async (c, s) =>
        {
            c.Send(c.Packet(Application, Stream(0, 1, new byte[15_000])));
            await s.ReadAsync();
            _ = s.ReadAsync(); // the next, for which there is nothing yet: the server is done with what came
        }),
        ["room on all of them"] = (FrameType.MaxData, static (c, _) => Do(() => c.Send(c.Packet(Application, Frame(FrameType.ResetStream, 4, 0, 20_000))))),
        ["other streams"] = (FrameType.MaxOneWayStreams, static async (c, _) =>
        {
            c.Send(c.Packet(Application, Stream(2, 0, [1], isLast: true)));
            IQuicStream other = (await c.Link.AcceptAsync())!;
            await other.ReadAsync(new byte[10]);
            await other.DisposeAsync();
        }),
        ["other requests"] = (FrameType.MaxStreams, static async (c, _) =>
        {
            c.IsLost = static _ => false;
            for (long id = 4; id <= 8; id += 4)
            {
                c.Say(Stream(id, 0, [1], isLast: true));
                IQuicStream request = (await c.Link.AcceptAsync())!;
                await request.ReadAsync(new byte[10]);
                await request.WriteAsync(new byte[1], isLast: true);
                await request.DisposeAsync();
            }

            c.Hear();
            int first = c.Datagrams.Count;
            c.IsLost = at => at == first;
            c.AcknowledgeAll(); // which ends them
        }),
        ["a name that is not used any more"] = (FrameType.RetireConnectionId, static (c, _) => Do(() => c.Send(c.Packet(Application, [FrameType.NewConnectionId, 1, 1, 4, .. c.Name, .. new byte[16]])))),
    };

    private static Task Do(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    public static TheoryData<string> ToldAgain => [.. s_told.Keys];

    /// <summary>RFC 9000, 13.3: what the client has to know is told until it does.</summary>
    [Theory]
    [MemberData(nameof(ToldAgain))]
    public async Task What_was_told_is_told_again(string what)
    {
        (byte type, Func<QuicClient, IQuicStream, Task> does) = s_told[what];
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client, isLast: false);
        client.HearAll();
        Lose(client);
        int before = client.Datagrams.Count;
        await does(client, stream);
        client.Hear();
        Assert.True(client.Datagrams.Count > before);
        Assert.DoesNotContain(client.Heard, h => h.Type == type);
        for (int i = 0; i < 5 && !client.Heard.Any(h => h.Type == type); i++)
            Wait(client);
        Heard again = client.Heard.First(h => h.Type == type);
        client.HearAll();
        int count = client.Heard.Count(h => h.Type == type && h.Numbers.SequenceEqual(again.Numbers));
        Assert.InRange(count, 1, 2); // the client is asked by two packets
        Wait(client);
        Assert.Equal(count, client.Heard.Count(h => h.Type == type && h.Numbers.SequenceEqual(again.Numbers)));
    }

    /// <summary>13.3: of what the client may send, only the last word is told again.</summary>
    [Fact]
    public async Task What_is_not_so_any_more_is_not_told_again()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client, isLast: false);
        client.HearAll();
        Lose(client);
        client.Send(client.Packet(Application, [.. Stream(0, 1, new byte[15_000]), .. Frame(FrameType.ResetStream, 4, 0, 20_000)]));
        await stream.ReadAsync();
        ValueTask<ReadOnlyMemory<byte>> next = stream.ReadAsync(); // the server is done with what came
        client.Hear();
        client.Send(client.Packet(Application, [.. Stream(0, 15_001, new byte[15_000]), .. Frame(FrameType.ResetStream, 8, 0, 5_000)]));
        await next;
        _ = stream.ReadAsync();
        client.Hear();
        await WriteAsync(client, stream, 3);
        client.AcknowledgeAll();
        client.HearAll();
        Assert.Equal([[0, 50_001]], client.Heard.Where(static h => h.Type == FrameType.MaxStreamData).Select(static h => h.Numbers));
        Assert.Equal([[80_001]], client.Heard.Where(static h => h.Type == FrameType.MaxData).Select(static h => h.Numbers));
    }

    /// <summary>
    /// 6.2.3: a client that says its hello again, or asks whether anybody is there, has not had the answer. It gets it at once, and not a second later, which is how long the
    /// server waits for one that it knows nothing of. That is a few times only, for the answer may be on its way.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_client_that_asks_again_is_answered_at_once(bool saysHello)
    {
        QuicClient client = Client();
        byte[] hello = client.Tls.SayHello()[5..];
        client.SayCrypto(Initial, hello);
        client.Hear();
        void Ask(int after)
        {
            client.Now += after;
            client.Say(Initial, saysHello ? Crypto(0, hello[..1000]) : [FrameType.Ping]);
        }

        int Told() => client.Heard.Count(static h => h is { Space: Initial, Type: FrameType.Crypto } && h.Numbers[0] == 0); // and the client says nothing of it

        Assert.Equal(1, Told());
        Ask(1000); // which may have crossed the answer
        Assert.Equal(1, Told());
        for (int i = 1; i <= 3; i++)
        {
            Ask(100_000);
            Assert.Equal(1 + i, Told());
        }

        Ask(100_000);
        Assert.Equal(4, Told());
        Assert.InRange(Wait(client), 100_000, Second); // and from then on when it is time
        Assert.Equal(5, Told());
    }

    /// <summary>The same behind the hello, once all was told and nothing of it was acknowledged.</summary>
    [Fact]
    public void A_client_that_asks_for_the_rest_of_a_handshake_gets_it_at_once()
    {
        QuicClient client = Client();
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        client.Now += Trip;
        client.Say(Initial, client.Acknowledgment(Initial));
        int Told() => client.Heard.Count(static h => h is { Space: Handshake, Type: FrameType.Crypto } && h.Numbers[0] == 0);
        client.Now += Trip;
        client.Say(Handshake, FrameType.Ping); // it is there, and gets the rest
        Assert.Equal(1, Told());
        for (int i = 0; i < 2; i++) // what waited for room goes first
        {
            client.Now += 30_000;
            client.Say(Handshake, FrameType.Ping);
        }

        Assert.Equal(2, Told());
        client.Say(Handshake, client.Acknowledgment(Handshake)); // which asks nothing
        client.Now += 30_000;
        client.Say(Handshake, FrameType.Ping); // nor is anything lacking now
        Assert.Equal(2, Told());
    }

    /// <summary>The end of the handshake is told again too, and so are the sessions that TLS gives.</summary>
    [Fact]
    public void The_end_of_the_handshake_is_told_again()
    {
        QuicClient client = Client();
        client.Begin();
        Lose(client);
        client.SayCrypto(Handshake, client.Tls.FinishMessage);
        client.Tls.Finish();
        client.Hear();
        Assert.Empty(client.Tls.Sessions);
        Wait(client);
        Wait(client);
        Assert.Contains(client.Heard, static h => h.Type == FrameType.HandshakeDone);
        Assert.Equal(2, client.Tls.Sessions.Count);
    }

    /// <summary>6.2.2: when the client goes on by other keys, it is there: it is not waited for as long as before.</summary>
    [Fact]
    public void A_client_that_goes_on_is_not_waited_for_long()
    {
        QuicClient client = Client();
        client.Begin();
        client.IsLost = static _ => true;
        Wait(client);
        long twice = Wait(client);
        Assert.Equal(2 * twice, Wait(client));
        client.SayCrypto(Handshake, client.Tls.FinishMessage);
        client.Hear();
        Assert.InRange(Wait(client), twice / 2, twice / 2 + 25_000);
    }

    // ---- How much is on its way ------------------------------------------------------------------------------------------

    /// <summary>7: no more than the window leaves, whatever there is; but the client is still asked, and what came is still acknowledged.</summary>
    [Fact]
    public async Task The_window_holds_what_leaves()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        client.HearAll();
        int before = client.Datagrams.Count;
        ValueTask waits = stream.WriteAsync(new byte[1_000_000], isLast: true);
        client.Hear();
        for (int i = 0; i < 10; i++) // what is left of the pace
        {
            client.Now += 1_000;
            client.Hear();
        }

        Assert.InRange(client.Datagrams.Count - before, 10, 11);
        before = client.Datagrams.Count;
        client.Say(FrameType.Ping);
        client.Say(FrameType.Ping);
        Assert.Equal(before + 1, client.Datagrams.Count);
        Assert.InRange(client.Datagrams[^1], 20, 60); // which holds nothing else
        Wait(client);
        Assert.Equal(before + 3, client.Datagrams.Count);
        client.AcknowledgeAll();
        client.HearAll();
        Assert.True(client.Sent(0).IsEnded);
        await waits;
    }

    /// <summary>7.3.2 and 7.6: a loss makes the window smaller; and when nothing comes for long, it is the least that there is.</summary>
    [Fact]
    public async Task Losses_make_the_window_smaller()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        ValueTask waits = stream.WriteAsync(new byte[3_000_000], isLast: true);

        int Round()
        {
            int before = client.Datagrams.Count;
            client.Now += Trip;
            client.AcknowledgeAll();
            for (int i = 0; i < 8; i++)
            {
                client.Now += 1_000;
                client.Hear();
            }

            return client.Datagrams.Count - before;
        }

        client.Hear();
        int[] rounds = [Round(), Round(), Round()];
        Assert.True(rounds[2] > 60, string.Join(' ', rounds));
        Lose(client);
        int full = Round();
        Round();
        Assert.InRange(Round(), full * 0.6, full * 0.8);

        // The client is out of reach for two seconds
        client.IsLost = static _ => true;
        for (long until = client.Now + 2 * Second; client.Now < until;)
            Wait(client);
        client.IsLost = static _ => false;
        Wait(client);
        Assert.InRange(Round(), 2, 4);
        client.HearAll();
        Assert.True(client.Sent(0).IsEnded);
        await waits;
    }

    // ---- What only acknowledges ----------------------------------------------------------------------------------------------

    /// <summary>13.2.4: a client that only sends is made to say what it has heard, now and then: else the server would remember all that it told it.</summary>
    [Fact]
    public void A_client_that_only_sends_is_asked_now_and_then()
    {
        QuicClient client = Connect();
        for (int i = 0; i < 400; i++)
            client.Say(FrameType.Ping);
        Assert.InRange(client.Heard.Count(static h => h.Type == FrameType.Ping), 5, 7); // of 200 acknowledgments
    }

    // ---- Time that goes by -----------------------------------------------------------------------------------------------------

    /// <summary>10.1: when nothing goes on for as long as either end said, the connection is over, and nobody is told.</summary>
    [Theory]
    [InlineData(20_000, 30_000)]
    [InlineData(40_000, 30_000)]
    [InlineData(0, 30_000)]
    [InlineData(20_000, 10_000)]
    public async Task A_client_that_says_nothing_has_gone(int its, int ours)
    {
        QuicClient client = Connect(Limits with { IdleTimeout = ours }, [.. s_wide, .. Parameter(1, Number(its))]);
        long from = client.Now;
        IQuicStream stream = await BeginAsync(client, isLast: false);
        client.AcknowledgeAll();
        Assert.Equal(1, await stream.ReadAsync(new byte[10]));
        ValueTask<int> waits = stream.ReadAsync(new byte[10]);
        client.Datagrams.Clear();
        while (!client.Link.IsGone)
            Wait(client);
        Assert.Equal(1000 * (its == 0 ? ours : Math.Min(its, ours)), client.Now - from);
        await Assert.ThrowsAnyAsync<IOException>(async () => await waits);
        Assert.Empty(client.Ends);
    }

    /// <summary>10.1: however little the client would wait, it is given the time for a few packets that are lost.</summary>
    [Fact]
    public void A_connection_is_not_over_for_a_packet_that_is_late()
    {
        QuicClient client = Connect(parameters: [.. s_wide, .. Parameter(1, Number(1))]);
        long from = client.Now;
        while (!client.Link.IsGone)
            Wait(client);
        Assert.InRange(client.Now - from, 3 * (Trip + 25_000) - Trip, 3 * (4 * Trip + 25_000));
    }

    /// <summary>10.1: what the server sends is a sign of life once, and not each time that it asks.</summary>
    [Fact]
    public async Task A_client_that_answers_nothing_has_gone()
    {
        QuicClient client = Connect();
        IQuicStream stream = await BeginAsync(client);
        client.AcknowledgeAll();
        client.Now += 10 * Second;
        await stream.WriteAsync(new byte[10], isLast: true);
        client.Hear();
        long from = client.Now;
        while (!client.Link.IsGone)
            Wait(client);
        Assert.Equal(30 * Second, client.Now - from);
        Assert.InRange(client.Heard.Count(static h => h.Type is >= 8 and < 16), 8, 24); // twice each time, and half as often each time
    }

    /// <summary>RFC 9001, 6.5: when the client changes its key, packets by the one before are taken for a while, for some are late; and then no more.</summary>
    [Fact]
    public void The_key_before_is_forgotten()
    {
        var client = new QuicClient(cnsa.Identity, null, s_wide) { UpdatesAfter = 10 };
        _clients.Add(client);
        client.Connect();
        byte[] late = client.Packet(Application, Stream(0, 0, [1])), tooLate = client.Packet(Application, Stream(4, 0, [1]));
        for (int i = 0; i < 12; i++)
            client.Say(FrameType.Ping);
        client.Send(late);
        Assert.True(client.Link.AcceptAsync().IsCompleted);
        client.Now += 3 * (4 * Trip + 25_000);
        client.Hear();
        client.Send(tooLate);
        Assert.False(client.Link.AcceptAsync().IsCompleted);
        client.Heard.Clear();
        client.Say(FrameType.Ping);
        client.Say(FrameType.Ping);
        Assert.Contains(client.Heard, static h => h.Type == FrameType.Ack);
    }

    /// <summary>A handshake takes ten seconds, whatever the client says meanwhile.</summary>
    [Fact]
    public void A_handshake_that_goes_on_for_ever_is_over()
    {
        QuicClient client = Client();
        long from = client.Now;
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        while (!client.Link.IsGone)
        {
            client.Now = Math.Min(client.Now + 100_000, Math.Max(client.Now, client.Link.LookAt));
            client.Say(Initial, FrameType.Ping);
        }

        Assert.Equal(10 * Second, client.Now - from);
    }

    /// <summary>8.1 and RFC 9002, 6.2.2.1: who may be sent nothing more is not asked. Once it has said something, it is, at once.</summary>
    [Fact]
    public void A_client_that_may_not_be_there_is_not_asked()
    {
        QuicClient client = Client();
        client.IsLost = static _ => true;
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        Assert.Equal(6, client.Datagrams.Count);
        for (int i = 0; i < 5; i++)
        {
            client.Now += Second;
            client.Hear();
        }

        Assert.Equal(6, client.Datagrams.Count);
        Assert.Equal(10 * Second, client.Link.LookAt - 1_000_000);
        client.IsLost = static _ => false;
        client.Send(new byte[1200]);
        client.Hear();
        Assert.Contains(client.Heard, static h => h is { Space: Initial, Type: FrameType.Crypto } && h.Numbers[0] == 0);
        client.Send(new byte[1200]);
        client.Hear();
        Assert.InRange(Wait(client), 1_900_000, 2_100_000); // the second time, and not the sixth
    }

    /// <summary>10.2: when the connection is over, its name is kept for a while, for a client that goes on to be told again. Then nothing is known of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_that_is_over_is_forgotten(bool byServer)
    {
        QuicClient client = Connect();
        if (byServer)
            await client.Link.CloseAsync(0x100);
        else
            client.Send(client.Packet(Application, [FrameType.CloseByApplication, 0, 0]));
        client.Hear();
        Assert.False(client.Link.IsGone);
        long from = client.Now;
        client.Now += 60_000;
        client.Say(FrameType.Ping);
        Assert.Equal(byServer ? 2 : 0, client.Ends.Length);
        Assert.False(client.Link.IsGone);
        Wait(client);
        Assert.True(client.Link.IsGone);
        Assert.InRange(client.Now - from, 3 * (Trip + 25_000), 3 * (4 * Trip + 25_000));
        client.Say(FrameType.Ping);
        Assert.Equal(byServer ? 2 : 0, client.Ends.Length);
    }
}
