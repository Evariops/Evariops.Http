using Evariops.Http.Http3;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>A client that is elsewhere than before, as when its router has given it another port, or whoever says that it is (RFC 9000, 8.2 and 9).</summary>
public sealed class QuicMoves(CnsaIdentity cnsa) : IClassFixture<CnsaIdentity>, IDisposable
{
    private const int Second = 1_000_000;

    private static readonly Place s_first = new("a", 1), s_other = new("a", 2), s_elsewhere = new("b", 1);

    private readonly List<QuicClient> _clients = [];

    public void Dispose() => _clients.ForEach(static c => c.Dispose());

    private QuicClient Connect()
    {
        var client = new QuicClient(cnsa.Identity, null, Parameters(data: 100_000_000, streamData: 100_000_000), at: s_first);
        _clients.Add(client);
        client.Connect();
        client.HearAll();
        Forget(client);
        return client;
    }

    private static void Forget(QuicClient client)
    {
        client.Heard.Clear();
        client.Went.Clear();
        client.Datagrams.Clear();
    }

    /// <summary>A stream that the server has more to send on than may be on its way.</summary>
    private static async Task<IQuicStream> BeginAsync(QuicClient client, int length)
    {
        client.Say(Stream(0, 0, [1], isLast: true));
        IQuicStream stream = (await client.Link.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!;
        _ = stream.WriteAsync(new byte[length], true).AsTask();
        client.Hear();
        return stream;
    }

    private static byte[][] Asked(QuicClient client) => [.. client.Heard.Where(static h => h.Type == FrameType.PathChallenge).Select(static h => h.Bytes)];

    /// <summary>The client gives back what it was asked to: a whole datagram, as it has to.</summary>
    private static void Answer(QuicClient client, byte[] value)
    {
        client.Send(client.Packet(Application, [FrameType.PathResponse, .. value], length: 1200));
        client.Hear();
    }

    private static int BytesTo(QuicClient client, IPath place) => client.Went.Zip(client.Datagrams).Where(w => place.Equals(w.First)).Sum(static w => w.Second);

    // ---- Another port ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// 9.3: from the first packet that comes from elsewhere on, the client is there, and is asked to show that it is. Until it has, little goes there. So is whoever is where
    /// it was.
    /// </summary>
    [Fact]
    public async Task A_client_is_followed_and_has_to_show_that_it_is_there()
    {
        QuicClient client = Connect();
        await BeginAsync(client, 200_000);
        Forget(client);
        client.Now += Trip;
        client.At = s_other;
        int gone = 0; // to where it was
        client.IsLost = at => s_first.Equals(client.Went[at]) && gone++ > 0;
        byte[] packet = client.Packet(Application, client.Acknowledgment(Application));
        client.Send(packet);
        client.Hear();
        Assert.Equal([s_other, s_first], client.Went); // and none of the stream, though there is room for it
        Assert.InRange(client.Datagrams[0], 40, 3 * packet.Length); // 8.2.1: less than a whole one, for no more may go there
        Assert.Equal(1200, client.Datagrams[1]);
        byte[][] asked = Asked(client);
        Assert.Equal(2, asked.Length);
        Assert.NotEqual(asked[0], asked[1]);

        // It is there. That whole datagrams get to it is still to be known, and does not keep the rest waiting
        Forget(client);
        client.Now += Trip;
        Answer(client, asked[0]);
        Assert.All(client.Went, static to => Assert.Equal(s_other, to));
        Assert.Equal(1200, client.Datagrams[0]);
        Assert.InRange(client.Datagrams.Count, 3, 200);
        Answer(client, Assert.Single(Asked(client)));
        for (int i = 0; i < 200 && !client.IsEnded(0); i++)
        {
            client.Now = Math.Max(client.Now + Trip, Math.Min(client.Link.LookAt, client.Now + Second));
            client.AcknowledgeAll();
        }

        Assert.Equal(200_000, client.Sent(0).Bytes.Length); // and none of it went to where it was
        Assert.InRange(client.Went.Count(static to => s_first.Equals(to)), 0, 5);
        Assert.Single(Asked(client)); // nor is it asked any more
    }

    /// <summary>9.4: another port is most likely the same way, and what is known of it holds. Another machine is not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_known_of_the_way_holds_for_another_port(bool isSameHost)
    {
        QuicClient client = Connect();
        await BeginAsync(client, 2_000_000);
        for (int i = 0; i < 8; i++) // more and more may be on its way
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        client.Now += Trip;
        client.At = isSameHost ? s_other : s_elsewhere;
        Forget(client);
        client.AcknowledgeAll();
        byte[] asked = Asked(client)[0];
        client.Now += Trip;
        Answer(client, asked);
        for (int i = 0; i < 3; i++) // what waited for its time to leave
        {
            client.Now += Trip / 3;
            client.Hear();
        }

        client.Now += Trip;
        Forget(client);
        client.AcknowledgeAll();
        for (int i = 0; i < 10; i++)
        {
            client.Now += 1000;
            client.Hear();
        }

        Assert.InRange(client.Datagrams.Count, isSameHost ? 40 : 1, isSameHost ? 2000 : 30);
    }

    /// <summary>What went where the client was no more is told again at once, and nothing of it is missing in the end.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_went_to_where_it_was_is_told_again(bool isSameHost)
    {
        QuicClient client = Connect();
        await BeginAsync(client, 300_000);
        for (int i = 0; i < 3; i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        client.IsLost = at => s_first.Equals(client.Went[at]); // from now on, nobody is there
        client.Now += Trip;
        client.AcknowledgeAll();
        client.Now += Trip;
        client.At = isSameHost ? s_other : s_elsewhere;
        client.Say(FrameType.Ping);
        long since = client.Now;
        for (int said = 0, i = 0; i < 1000 && !client.IsEnded(0); i++)
        {
            byte[][] asked = Asked(client);
            for (; said < asked.Length; said++)
                Answer(client, asked[said]);
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.Equal(300_000, client.Sent(0).Bytes.Length);
        Assert.InRange(client.Now - since, Trip, Second / 2);
    }

    // ---- Who says so and is not there --------------------------------------------------------------------------------------

    /// <summary>8 and 9.3.1: he may have somebody else flooded so. No more goes there than three times what came from there, however long it lasts.</summary>
    [Fact]
    public async Task Little_goes_to_who_does_not_show_himself()
    {
        QuicClient client = Connect();
        await BeginAsync(client, 200_000);
        client.IsLost = at => s_elsewhere.Equals(client.Went[at]);
        client.At = s_elsewhere;
        int came = 0;
        for (int i = 0; i < 20; i++)
        {
            byte[] packet = client.Packet(Application, [FrameType.Ping]);
            came += packet.Length;
            client.Send(packet);
            client.Hear();
            Assert.InRange(BytesTo(client, s_elsewhere), 0, 3 * came);
            client.Now += 100_000;
            client.Hear();
        }

        Assert.InRange(BytesTo(client, s_elsewhere), 40, 3 * came);
    }

    /// <summary>What may not go there yet is no reason to look again at once, and again: the connection waits for the client, or for its own time to ask it again.</summary>
    [Fact]
    public void What_may_not_go_there_yet_waits()
    {
        QuicClient client = Connect();
        client.At = s_other;
        client.IsLost = static _ => true;
        client.Say(FrameType.Ping); // it wants to be told that this came, and may not
        int looks = 0;
        for (long since = client.Now; client.Now < since + 3 * Second; looks++) // and then it is given up
        {
            client.Hear();
            Assert.True(client.Link.LookAt > client.Now);
            client.Now = client.Link.LookAt;
        }

        Assert.InRange(looks, 3, 10);
    }

    /// <summary>9.3.2: whoever is on the way may send a packet of the client from elsewhere, before it comes by itself. The connection goes back to where the client is.</summary>
    [Fact]
    public async Task The_connection_goes_back_when_nobody_is_there()
    {
        QuicClient client = Connect();
        await BeginAsync(client, 200_000);
        client.At = s_elsewhere;
        client.IsLost = at => s_elsewhere.Equals(client.Went[at]);
        client.Now += Trip;
        client.AcknowledgeAll();
        long since = client.Now;
        int asked = client.Went.Count(static to => s_elsewhere.Equals(to));
        Forget(client);
        while (!client.Went.Contains(s_first) || Asked(client).Length == client.Went.Count(static to => s_first.Equals(to)))
        {
            Assert.InRange(client.Now - since, 0, 4 * Second);
            client.Now = Math.Max(client.Now + 1, client.Link.LookAt);
            client.Hear();
        }

        Assert.InRange(client.Now - since, 2 * Second, 4 * Second); // 8.2.4: three times the patience for a way that nothing is known of
        Assert.Equal(1, asked);

        // It goes on there as if nothing had been
        client.At = s_first;
        for (int i = 0; i < 1000 && !client.IsEnded(0); i++)
        {
            client.Now += Trip;
            client.AcknowledgeAll();
        }

        Assert.Equal(200_000, client.Sent(0).Bytes.Length);
    }

    /// <summary>9.3.3: at once, if the client goes on from where it was. It need not show itself there again.</summary>
    [Fact]
    public async Task The_connection_goes_back_with_its_client()
    {
        QuicClient client = Connect();
        await BeginAsync(client, 200_000);
        client.Now += Trip;
        client.At = s_elsewhere;
        client.AcknowledgeAll();
        client.At = s_first;
        client.Now += Trip;
        Forget(client);
        client.AcknowledgeAll();
        Assert.InRange(client.Went.Count, 2, 100);
        Assert.All(client.Went, static to => Assert.Equal(s_first, to));
    }

    // ---- What moves nobody --------------------------------------------------------------------------------------------------

    /// <summary>9.3: only the last packet says where the client is. One that comes late does not, wherever it comes from.</summary>
    [Fact]
    public void A_packet_that_is_late_moves_nobody()
    {
        QuicClient client = Connect();
        byte[] late = client.Packet(Application, [FrameType.Ping]);
        client.Say(FrameType.Ping);
        Forget(client);
        client.At = s_other;
        client.Send(late);
        client.Now += Trip;
        client.Hear();
        Assert.Equal(client.Next(Application) - 1, Assert.Single(client.Heard, static h => h.Type == FrameType.Ack).Numbers[0]); // it was taken all the same
        Assert.All(client.Went, static to => Assert.Equal(s_first, to));
        Assert.Empty(Asked(client));
    }

    /// <summary>9.1: nor does one that only finds out whether another way leads anywhere. It is answered there, and nowhere else (8.2.2).</summary>
    [Fact]
    public void A_packet_that_only_asks_is_answered_where_it_came_from()
    {
        QuicClient client = Connect();
        client.At = s_elsewhere;
        client.Send(client.Packet(Application, [FrameType.PathChallenge, 1, 2, 3, 4, 5, 6, 7, 8], length: 1200));
        client.Hear();
        Assert.Equal(1, client.Went.Count(static to => s_elsewhere.Equals(to)));
        Assert.Equal(1200, client.Datagrams[client.Went.IndexOf(s_elsewhere)]);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], Assert.Single(client.Heard, static h => h.Type == FrameType.PathResponse).Bytes);
        Assert.Empty(Asked(client));
        client.At = s_first;
        Forget(client);
        client.Say(FrameType.Ping);
        client.HearAll();
        Assert.All(client.Went, static to => Assert.Equal(s_first, to));
    }

    /// <summary>What cannot be read moves nobody either, and changes nothing.</summary>
    [Fact]
    public void A_packet_of_somebody_else_moves_nobody()
    {
        QuicClient client = Connect();
        client.At = s_elsewhere;
        byte[] packet = client.Packet(Application, [FrameType.Ping]);
        packet[^1] ^= 1;
        client.Send(packet);
        client.Hear();
        Assert.Empty(client.Went);
        Assert.Equal(s_first, client.Link.Path);
    }

    // ---- What is asked --------------------------------------------------------------------------------------------------------

    /// <summary>8.2.1: it is asked again when no answer comes, by something new each time, and later each time. Any of the last ones will do for an answer (8.2.3).</summary>
    [Fact]
    public void It_is_asked_again_until_it_answers()
    {
        QuicClient client = Connect();
        client.At = s_other;
        client.Send(client.Packet(Application, [FrameType.Ping], length: 1200));
        client.Hear();
        List<long> at = [client.Now];
        while (at.Count < 4)
        {
            int before = Asked(client).Length;
            client.Now = Math.Max(client.Now + 1, client.Link.LookAt);
            client.Hear();
            if (Asked(client).Length > before)
                at.Add(client.Now);
        }

        long[] pauses = [.. at.Zip(at.Skip(1), static (one, next) => next - one)];
        Assert.InRange(pauses[1], 3 * pauses[0] / 2, 5 * pauses[0] / 2);
        Assert.InRange(pauses[2], 3 * pauses[1] / 2, 5 * pauses[1] / 2);
        byte[][] asked = Asked(client);
        Assert.Equal(asked.Length, asked.Select(Convert.ToHexString).Distinct().Count());

        Answer(client, new byte[8]); // which is not what was asked, and is no answer
        Answer(client, asked[0]);
        client.Now += 5 * Second;
        client.Hear();
        Assert.Equal(s_other, client.Link.Path);
        Assert.Empty(client.Ends);
    }

    /// <summary>8.2.2: the client is answered by a whole datagram, so that it knows as well that they get there.</summary>
    [Fact]
    public void An_answer_is_a_whole_datagram()
    {
        QuicClient client = Connect();
        client.Say(FrameType.PathChallenge, 1, 2, 3, 4, 5, 6, 7, 8);
        Assert.Contains(1200, client.Datagrams);
        Assert.Single(client.Heard, static h => h.Type == FrameType.PathResponse);
    }
}
