using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>What becomes of packets that were sent, one row of numbers after the other, where a whole connection does not show it (RFC 9002).</summary>
public sealed class RecoveryTests : ITeller
{
    private const int Handshake = 1, Application = 2, Size = 1000;

    private readonly Recovery _recovery;
    private readonly List<long> _lost = [];
    private long _now = 1_000_000;

    public RecoveryTests() => _recovery = new Recovery(this) { Congestion = { IsHeld = true } };

    void ITeller.Arrive(int space, in Sent told)
    {
    }

    void ITeller.Lose(int space, in Sent told) => _lost.Add(told.Start);

    bool ITeller.HasNews(int space) => false;

    /// <summary>A packet that tells its own number.</summary>
    private void Send(int space = Application)
    {
        _recovery.Add(space, new Sent(Told.Room, Start: _recovery.Next(space)));
        _recovery.Send(space, Size, isEliciting: true, _now);
    }

    private void Hear(long first, long last, int space = Application)
    {
        _recovery.Take(space, first, last, last);
        _recovery.EndAcknowledgment(space, last, delay: 0, _now);
    }

    /// <summary>6.2.1: a client may wait before it acknowledges what is of the application, and nothing else.</summary>
    [Fact]
    public void Only_an_open_connection_waits_for_acknowledgments_that_wait()
    {
        Send();
        Assert.Equal(_now + 999_000 + 25_000, _recovery.LookAt(maySend: true));
        Send(Handshake);
        Assert.Equal(_now + 999_000, _recovery.LookAt(maySend: true));
        Assert.Equal(long.MaxValue, _recovery.LookAt(maySend: false));
    }

    /// <summary>7.6: when all was lost for longer than three times the patience, the path is taken for another. When one came meanwhile, it was only a bad path.</summary>
    [Theory]
    [InlineData(-1, 280, true)]
    [InlineData(-1, 260, false)]
    [InlineData(4, 280, false)]
    public void A_path_is_lost_when_nothing_came(int came, int milliseconds, bool isLost)
    {
        Send();
        _now += 20_000;
        Hear(0, 0); // 20 ms, give or take 10: with the delay, 85 in the worst case
        for (int i = 0; i < 30; i++)
        {
            Send();
            _now += 20_000;
            Hear(1 + i, 1 + i);
        }

        // 20 ms, and nearly nothing more or less: 46 ms, and three times that is 138
        long first = _recovery.Next(Application);
        for (int i = 0; i <= 8; i++)
        {
            Send();
            _now += milliseconds * 1000 / 2 / 8;
        }

        if (came >= 0)
            _recovery.Take(Application, first + came, first + came, long.MaxValue);
        for (int i = 0; i < 4; i++)
            Send();
        _now += 20_000;
        Hear(first + 9, first + 12);
        Assert.Equal(came < 0 ? 9 : 8, _lost.Count);
        Assert.Equal(isLost, _recovery.Congestion.Window <= Congestion.LeastWindow + 4 * Size);
    }

    /// <summary>What was sent and has come is forgotten, and its place taken by others: a connection that goes on for ever holds no more than one that began.</summary>
    [Fact]
    public void Nothing_is_kept_of_what_has_come()
    {
        for (int round = 0; round < 2; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20_000; i++)
            {
                Send();
                _now += 100;
                if (i % 10 == 9)
                    Hear(_recovery.Next(Application) - 10, _recovery.Next(Application) - 1);
            }

            if (round > 0)
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000);
        }

        Assert.Equal(0, _recovery.Congestion.Flying);
        Assert.Empty(_lost);
    }
}
