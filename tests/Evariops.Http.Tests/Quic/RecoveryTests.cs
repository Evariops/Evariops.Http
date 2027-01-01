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
        Assert.Equal(isLost, _recovery.Congestion.Window <= 2 * QuicLink.LeastDatagram + 4 * Size);
    }

    /// <summary>RFC 9000, 14.4: that a larger datagram did not get there says that the path does not take it, and not that it is full.</summary>
    [Fact]
    public void A_larger_datagram_that_is_lost_says_nothing_of_the_others()
    {
        _recovery.Size.Allow(65_527);
        for (int i = 0; i < 10; i++)
            _recovery.Size.Fill();
        long window = _recovery.Congestion.Window;
        for (int i = 0; i < 2; i++)
        {
            long number = _recovery.Next(Application);
            _recovery.Try(_recovery.Size.Next(60_000, _now), _now);
            Assert.Equal((1_452, number), (_recovery.Congestion.Flying, _recovery.Size.Asked));
            for (int behind = 0; behind < 3; behind++)
                Send();
            _now += 20_000;
            Hear(number + 1, number + 3);
            Assert.Equal((0, PacketNumber.None), (_recovery.Congestion.Flying, _recovery.Size.Asked));
            Assert.InRange(_recovery.Congestion.Window, window += 3 * Size, int.MaxValue); // it grows as ever
        }

        Assert.Empty(_lost);
        _recovery.Try(_recovery.Size.Next(60_000, _now), _now);
        _now += 20_000;
        Hear(_recovery.Next(Application) - 1, _recovery.Next(Application) - 1);
        Assert.Equal(1_452, _recovery.Size.Value);
        _recovery.Try(_recovery.Size.Next(60_000, _now), _now);
        _now += 20_000;
        Hear(_recovery.Next(Application) - 1, _recovery.Next(Application) - 1);
        Assert.Equal((16_200, true), (_recovery.Size.Value, _recovery.Congestion.Window >= 2 * 16_200)); // there is room for two of them
    }

    /// <summary>RFC 8899, 4.3: when the large ones are lost one time after the other, or nothing is heard of them, those that follow are as small as they were at first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Large_ones_that_get_there_no_more_are_given_up(bool isAnyHeard)
    {
        _recovery.Size.Allow(1_500);
        for (int i = 0; i < 10; i++)
            _recovery.Size.Fill();
        for (long number = _recovery.Next(Application); _recovery.Size.Value < 1_452; number++)
        {
            _recovery.Try(_recovery.Size.Next(60_000, _now), _now);
            _now += 20_000;
            Hear(number, number);
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(1_452, _recovery.Size.Value);
            _now++;
            _recovery.Send(Application, 1_452, isEliciting: true, _now);
            if (isAnyHeard)
            {
                for (int small = 0; small < 3; small++)
                    _recovery.Send(Application, 100, isEliciting: true, _now);
                _now += 20_000;
                Hear(_recovery.Next(Application) - 3, _recovery.Next(Application) - 1);
            }
            else
            {
                _now = _recovery.LookAt(maySend: true);
                _recovery.Look(_now, maySend: true);
            }
        }

        Assert.Equal(1_200, _recovery.Size.Value);
    }

    /// <summary>Sends until a number was left out, and gives it.</summary>
    private long LeaveOut()
    {
        while (true)
        {
            long before = _recovery.Next(Application);
            Send();
            if (_recovery.Next(Application) > before + 1)
                return before + 1;
            Hear(before, before);
        }
    }

    /// <summary>RFC 9000, 21.4: a number that no packet had overtakes none. Those that did not come are lost behind three others, and not two.</summary>
    [Fact]
    public void A_number_that_is_left_out_is_no_packet()
    {
        _recovery.LeaveOutSome();
        long number = LeaveOut();
        Assert.True(_recovery.HasLeftOut(Application, number, number) && _recovery.HasLeftOut(Application, 0, number + 1));
        Assert.False(_recovery.HasLeftOut(Application, 0, number - 1) || _recovery.HasLeftOut(Application, number + 1, number + 9) || _recovery.HasLeftOut(Handshake, number, number));
        Send();
        Send();
        Hear(number + 1, number + 2);
        Assert.Empty(_lost); // the one before has two behind it
        Send();
        Hear(number + 3, number + 3);
        Assert.Equal([number - 1], _lost);
    }

    /// <summary>The next is told once the client has said something of what is behind the one before: until then, that one is still to be found out by.</summary>
    [Fact]
    public void One_number_at_a_time_is_left_out()
    {
        _recovery.LeaveOutSome();
        long number = LeaveOut();
        Hear(number - 1, number - 1); // which says nothing of it
        for (int i = 0; i < 1_000; i++)
            Send();
        Assert.Equal(number + 1_001, _recovery.Next(Application));
        Assert.True(_recovery.HasLeftOut(Application, number, number));
        Hear(number + 1, number + 1_000);
        Assert.InRange(LeaveOut() - number, 1_000 + 64, 1_000 + 330);
    }

    /// <summary>7.6: nor did it come, where all others are lost.</summary>
    [Fact]
    public void A_path_is_lost_though_a_number_was_left_out()
    {
        Send();
        _now += 20_000;
        Hear(0, 0);
        _now += 1_000; // what left before the path was known does not count
        _recovery.LeaveOutSome();
        long first = LeaveOut() - 1; // the packet before it is the first that is lost
        _now += 1_000_000;
        for (int i = 0; i < 4; i++)
            Send();
        _now += 1_000_000;
        for (int i = 0; i < 4; i++)
            Send();
        _now += 20_000;
        Hear(first + 6, first + 9);
        Assert.Equal(5, _lost.Count);
        Assert.InRange(_recovery.Congestion.Window, 0, 2 * QuicLink.LeastDatagram + 4 * Size);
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
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000); // less than an object for each: a collection that another test brings about counts what a thread had left of its 8 KB
        }

        Assert.Equal(0, _recovery.Congestion.Flying);
        Assert.Empty(_lost);
    }
}
