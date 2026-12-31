using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>What routers that fill up say on the packets, both ways (ECN: RFC 3168; RFC 9000, 13.4).</summary>
public sealed class QuicMarks(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    private QuicClient Client(bool marks = true, IPath? at = null)
    {
        var client = new QuicClient(cnsa.Identity, null, Parameters(data: 100_000_000, streamData: 100_000_000), at: at, marks: marks);
        _clients.Add(client);
        return client;
    }

    private static async Task<IQuicStream> BeginAsync(QuicClient client, int length)
    {
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!;
        _ = stream.WriteAsync(new byte[length], true).AsTask();
        client.Hear();
        return stream;
    }

    private static byte[]? Told(QuicClient client, int space = Application) => client.Heard.Last(h => h.Space == space && h.Type is FrameType.Ack or FrameType.AckWithEcn) is { Type: FrameType.AckWithEcn } ack ? ack.Bytes : null;

    // ---- On what comes ------------------------------------------------------------------------------------------------------

    /// <summary>13.4.1: the client is told how many packets came with each mark, in each row of numbers by itself. It is told nothing as long as there is none.</summary>
    [Fact]
    public void The_client_is_told_of_the_marks_of_its_packets()
    {
        QuicClient client = Client();
        client.Says = Mark.Capable;
        client.Begin();
        Assert.True(Told(client, Initial)![0] >= 2); // its hello takes several
        client.Says = Mark.None;
        client.SayCrypto(Handshake, client.Tls.FinishMessage);
        client.Tls.Finish();
        client.HearAll();
        void Say(Mark mark, params byte[] frame)
        {
            client.Says = mark;
            client.Say(frame);
        }

        Say(Mark.None, FrameType.Ping);
        Say(Mark.None, FrameType.Ping);
        Assert.Null(Told(client));
        foreach ((Mark mark, byte[] told) in ((Mark, byte[])[])[(Mark.Capable, [2, 0, 0]), (Mark.Capable, [4, 0, 0]), (Mark.Congested, [4, 0, 2]), (Mark.Capable1, [4, 2, 2]), (Mark.None, [4, 2, 2])])
        {
            Say(mark, FrameType.Ping);
            Say(mark, FrameType.Ping); // two of them, and it is told at once
            Assert.Equal(told, Told(client));
        }

        Say(Mark.Capable, FrameType.Padding); // which wants no acknowledgment, and is a packet like the others
        Say(Mark.None, FrameType.Ping);
        Say(Mark.None, FrameType.Ping);
        Assert.Equal([5, 2, 2], Told(client));
    }

    /// <summary>One that comes twice is counted once.</summary>
    [Fact]
    public void A_packet_that_comes_twice_is_counted_once()
    {
        QuicClient client = Client().Connect();
        client.Says = Mark.Capable;
        byte[] packet = client.Packet(Application, [FrameType.Ping]);
        client.Send([.. packet]);
        client.Send([.. packet]);
        client.Say(FrameType.Ping);
        Assert.Equal([2, 0, 0], Told(client));
    }

    /// <summary>13.2.1: a router fills up, and the client is to know at once.</summary>
    [Fact]
    public void A_packet_that_a_router_has_marked_is_acknowledged_at_once()
    {
        QuicClient client = Client().Connect();
        client.HearAll();
        int before = client.Datagrams.Count;
        client.Says = Mark.Capable;
        client.Say(FrameType.Ping);
        Assert.Equal(before, client.Datagrams.Count); // which can wait
        client.Now += 30_000;
        client.Hear();
        before = client.Datagrams.Count;
        client.Says = Mark.Congested;
        client.Say(FrameType.Ping);
        Assert.Equal(before + 1, client.Datagrams.Count);
    }

    // ---- On what leaves ------------------------------------------------------------------------------------------------------

    /// <summary>13.4.2: routers may mark all that the server sends, once the client has told that it sees the marks.</summary>
    [Fact]
    public async Task Packets_may_be_marked_where_the_marks_get_through()
    {
        QuicClient client = Client().Connect();
        await BeginAsync(client, 100_000);
        for (int i = 0; i < 100 && !client.IsEnded(0); i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.True(client.IsEnded(0));
        Assert.All(client.Said, static mark => Assert.Equal(Mark.Capable, mark));
    }

    /// <summary>And none is where whoever carries them cannot say so.</summary>
    [Fact]
    public void Packets_are_not_marked_where_nobody_can()
    {
        QuicClient client = Client(marks: false).Connect();
        client.HearAll();
        Assert.All(client.Said, static mark => Assert.Equal(Mark.None, mark));
    }

    /// <summary>13.4.2.1: what the client tells cannot be, or it tells nothing: somebody on the way does something else with these bits, and they are left alone from there on.</summary>
    [Theory]
    [InlineData("nothing is told")]
    [InlineData("they are taken off")]
    [InlineData("they are others")]
    [InlineData("there are more than were sent")]
    [InlineData("there are less than before")]
    [InlineData("some are marked after they came")]
    public async Task Packets_are_marked_no_more_where_the_marks_do_not_get_through(string what)
    {
        QuicClient client = Client().Connect();
        client.HearAll();
        await BeginAsync(client, 300_000);
        Assert.Equal(Mark.Capable, client.Said[^1]);
        switch (what)
        {
            case "nothing is told":
                client.TellsMarks = false;
                break;
            case "they are taken off":
                client.Routers = static _ => Mark.None;
                break;
            case "they are others":
                client.Routers = static _ => Mark.Capable1;
                break;
            case "there are more than were sent":
                client.Marked[Application] = client.Marked[Application] with { Congested = 1000 };
                break;
            case "some are marked after they came":
                (long capable, _, long congested) = client.Marked[Application];
                client.Marked[Application] = new MarksTold(0, 0, capable + congested);
                break;
            default:
                client.Marked[Application] = default;
                break;
        }

        client.Now += Trip;
        client.AcknowledgeAll(); // of those that came before that, too
        client.Now += Trip;
        client.AcknowledgeAll();
        client.TellsMarks = true;
        client.Routers = static mark => mark;
        int before = client.Said.Count;
        for (int i = 0; i < 10; i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.True(client.Said.Count > before);
        Assert.All(client.Said.Skip(before), static mark => Assert.Equal(Mark.None, mark));
    }

    /// <summary>13.4.2.1: an acknowledgment that comes late tells of less than one before it. That is no sign of anything.</summary>
    [Fact]
    public async Task An_acknowledgment_that_is_late_changes_nothing()
    {
        QuicClient client = Client().Connect();
        client.HearAll();
        await BeginAsync(client, 300_000);
        byte[] late = client.Packet(Application, client.Acknowledgment(Application));
        client.Now += Trip;
        client.AcknowledgeAll();
        client.Now += Trip;
        client.AcknowledgeAll();
        client.Send(late);
        client.Now += Trip;
        int before = client.Said.Count;
        client.AcknowledgeAll();
        Assert.True(client.Said.Count > before);
        Assert.All(client.Said.Skip(before), static mark => Assert.Equal(Mark.Capable, mark));
    }

    /// <summary>A.4: where what may be marked is dropped, the first ones are lost, and the others get through without.</summary>
    [Fact]
    public void A_handshake_gets_through_where_marks_do_not()
    {
        QuicClient client = Client();
        client.IsLost = at => client.Said[at] == Mark.Capable;
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        long since = client.Now;
        for (int i = 0; i < 40 && !client.Heard.Any(static h => h is { Space: Initial, Type: FrameType.Crypto }); i++)
        {
            client.Now = Math.Max(client.Now + 1, Math.Min(client.Link.LookAt, client.Now + 1_000_000));
            client.Say(Initial, FrameType.Ping);
        }

        Assert.Contains(client.Heard, static h => h is { Space: Initial, Type: FrameType.Crypto });
        Assert.InRange(client.Now - since, 0, 2_000_000);
    }

    /// <summary>Nothing was heard of those that may be marked: what is told again may not be, whatever their number was.</summary>
    [Fact]
    public void What_is_told_again_for_want_of_an_answer_is_not_marked()
    {
        QuicClient client = Client();
        client.IsLost = static _ => true;
        client.SayCrypto(Initial, client.Tls.SayHello()[5..]);
        client.Hear();
        int first = client.Said.Count;
        Assert.InRange(first, 1, 9); // for the client has not shown yet that it is there
        Assert.All(client.Said, static mark => Assert.Equal(Mark.Capable, mark));
        client.Now += 100_000;
        client.Say(Initial, FrameType.Ping);
        Assert.True(client.Said.Count > first);
        Assert.All(client.Said.Skip(first), static mark => Assert.Equal(Mark.None, mark));
    }

    /// <summary>13.4.2: where the marks were lost says nothing of another way, and they are tried there.</summary>
    [Fact]
    public async Task Marks_are_tried_again_where_the_client_goes()
    {
        QuicClient client = Client(at: new Place("a", 1)).Connect();
        client.HearAll();
        await BeginAsync(client, 300_000);
        client.Routers = static _ => Mark.None;
        for (int i = 0; i < 3; i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.Equal(Mark.None, client.Said[^1]);
        client.Routers = static mark => mark;
        int before = client.Said.Count;
        Move(client, client.Acknowledgment(Application));
        for (int i = 0; i < 3; i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.Contains(Mark.Capable, client.Said.Skip(before));
        Assert.Equal(Mark.Capable, client.Said[^1]);
    }

    /// <summary>The same where what may be marked is dropped: what is lost there is told again without, though the client has heard some before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Marks_are_given_up_where_nothing_comes(bool moves)
    {
        QuicClient client = Client(at: new Place("a", 1)).Connect();
        client.HearAll();
        if (moves)
            Move(client, [FrameType.Ping]);
        client.IsLost = at => client.Said[at] != Mark.None || !Equals(client.Went[at], client.At);
        await BeginAsync(client, 3000);
        Assert.False(client.IsEnded(0));
        Assert.Equal(Mark.Capable, client.Said[^1]);
        long since = client.Now;
        while (!client.IsEnded(0))
        {
            client.Now = client.Link.LookAt;
            Assert.InRange(client.Now - since, 0, 4_000_000); // nothing is known of the way yet, and an answer may take a second
            client.Hear();
            client.AcknowledgeAll();
        }

        Assert.Equal(Mark.None, client.Said[^1]);
    }

    /// <summary>The client says that from elsewhere, and shows that it is there.</summary>
    private static void Move(QuicClient client, byte[] says)
    {
        client.At = new Place("b", 1);
        int before = client.Heard.Count;
        client.Now += Trip;
        client.Say(says);
        for (int i = 0; i < 2; i++) // it is asked twice, if the first datagram was not a whole one
        {
            if (client.Heard.Skip(before).FirstOrDefault(static h => h.Type == FrameType.PathChallenge) is not { } asked)
                break;
            before = client.Heard.Count;
            client.Now += Trip;
            client.Send(client.Packet(Application, [FrameType.PathResponse, .. asked.Bytes], length: 1200));
            client.Hear();
        }
    }

    /// <summary>RFC 9002, 7.1: a router that has marked a packet would have dropped it soon. Less is sent, and nothing is sent twice.</summary>
    [Fact]
    public async Task A_router_that_fills_up_is_sent_less()
    {
        int[] flying = new int[2];
        for (int marked = 0; marked < 2; marked++)
        {
            QuicClient client = Client().Connect();
            client.HearAll();
            await BeginAsync(client, 3_000_000);
            for (int i = 0; i < 6; i++)
            {
                client.Now += Trip;
                client.AcknowledgeAll();
            }

            if (marked == 1)
                client.Routers = static _ => Mark.Congested;
            client.Now += Trip;
            client.AcknowledgeAll();
            client.Routers = static mark => mark;
            for (int i = 0; i < 2; i++)
            {
                client.Now += Trip;
                client.AcknowledgeAll();
            }

            int before = client.Datagrams.Count;
            for (int i = 0; i < 10; i++)
            {
                client.Now += Trip / 10;
                client.Hear();
            }

            flying[marked] = client.Datagrams.Count - before;
            Assert.Equal(client.Sent(0).Bytes.Length, client.Heard.Where(static h => h.Type is >= 8 and < 16).Sum(static h => h.Bytes.Length));
            Assert.Equal(Mark.Capable, client.Said[^1]);
        }

        Assert.InRange(flying[1], 1, flying[0] * 9 / 10);
    }
}
