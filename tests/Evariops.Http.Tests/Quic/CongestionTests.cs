using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>How long a path takes, and how much it is given to carry (RFC 9002, 5 and 7; RFC 9438).</summary>
public sealed class CongestionTests
{
    private const int Datagram = QuicLink.LeastDatagram;

    private readonly RoundTrip _path = new();
    private readonly Congestion _congestion;
    private long _now = 1_000_000;

    public CongestionTests() => _congestion = new Congestion(_path) { IsHeld = true };

    // ---- The round trip ----------------------------------------------------------------------------------------

    /// <summary>5.3: the first says all, and each of the next changes the mean by an eighth.</summary>
    [Fact]
    public void A_round_trip_is_the_mean_of_the_last_ones()
    {
        Assert.Equal((333_000, 999_000), (_path.Smoothed, _path.Patience)); // before anything is known (6.2.2)
        _path.Take(80_000, 5_000, _now);
        Assert.Equal((80_000, 40_000, 80_000 + 4 * 40_000), (_path.Smoothed, _path.Variation, _path.Patience)); // whatever the client says that it waited
        _path.Take(120_000, 24_000, _now);
        Assert.Equal((120_000, 82_000, (3 * 40_000 + 16_000) / 4), (_path.Latest, _path.Smoothed, _path.Variation));
        _path.Take(90_000, 24_000, _now); // which would be less than the least that there was
        Assert.Equal((82_000 * 7 + 90_000) / 8, _path.Smoothed);
        Assert.Equal(90_000 * 9 / 8, _path.LostAfter);
    }

    /// <summary>5.2: after a path was of no use for long, the shortest round trip that it ever had says nothing any more.</summary>
    [Fact]
    public void A_path_that_may_be_another_is_timed_anew()
    {
        _path.Take(50_000, 0, _now);
        _path.Doubt();
        _path.Take(200_000, 100_000, _now);
        Assert.Equal((7 * 50_000 + 200_000) / 8, _path.Smoothed);
        _path.Take(300_000, 100_000, _now);
        Assert.Equal((7 * 68_750 + 200_000) / 8, _path.Smoothed);
    }

    /// <summary>6.1.2 and 6.2.1: over a cable of a metre there is a least time too, that a timer can tell.</summary>
    [Fact]
    public void A_short_path_is_given_a_millisecond()
    {
        for (int i = 0; i < 100; i++)
            _path.Take(50, 0, _now);
        Assert.Equal((1_000, 1_050), (_path.LostAfter, _path.Patience));
    }

    // ---- The window --------------------------------------------------------------------------------------------

    /// <summary>A round trip in which all the window leaves and comes.</summary>
    private void GoRound(long time = 100_000)
    {
        long sentAt = _now;
        int count = (int)(_congestion.Window / Datagram);
        for (int i = 0; i < count; i++)
            _congestion.Send(Datagram, sentAt);
        _now += time;
        _path.Take(time, 0, _now);
        for (int i = 0; i < count; i++)
        {
            _congestion.Land(Datagram);
            _congestion.Arrive(Datagram, sentAt, _now);
        }
    }

    /// <summary>7.3.1: twice as much each time, until something is lost.</summary>
    [Fact]
    public void The_window_doubles_at_first()
    {
        Assert.Equal(12_000, _congestion.Window);
        for (int i = 1; i <= 5; i++)
        {
            GoRound();
            Assert.Equal(12_000 << i, _congestion.Window);
        }

        Assert.Equal(0, _congestion.Flying);
    }

    /// <summary>7.2: two datagrams are on their way at least, whatever their size; and a connection that has just begun has ten of them, unless they are large.</summary>
    [Theory]
    [InlineData(1_452, 12_000)]
    [InlineData(8_952, 17_904)]
    [InlineData(16_200, 32_400)]
    public void A_window_has_room_for_two_datagrams(int size, int window)
    {
        _congestion.Resize(size);
        Assert.Equal(window, _congestion.Window);
        _now += 1_000_000;
        for (int i = 0; i < 2; i++)
        {
            Assert.True(_congestion.MaySend(_now), $"{i}"); // together, though nothing is known of the path yet
            _congestion.Send(size, _now);
        }

        for (int i = 0; i < 10; i++)
            _congestion.Lose(_now += 1_000_000, _now);
        Assert.Equal(2 * size, _congestion.Window);
    }

    /// <summary>14.4 of RFC 9000: a datagram that finds out whether the path takes it counts as the others do. They wait for it where that costs little.</summary>
    [Fact]
    public void A_larger_datagram_has_its_turn()
    {
        Assert.False(_congestion.HasRoomFor(12_001));
        _congestion.Send(Datagram, _now);
        Assert.True(_congestion.HasRoomFor(10_800));
        Assert.False(_congestion.HasRoomFor(10_801));
        Assert.True(_congestion.MakesRoomFor(3_000));
        Assert.False(_congestion.MakesRoomFor(3_001));
    }

    /// <summary>Ten round trips of a round, that take this long.</summary>
    private void TimeRound(long time)
    {
        long sentAt = _now;
        _now += time;
        _path.Take(time, 0, _now);
        for (int i = 0; i < 10; i++)
        {
            _congestion.Time(sentAt, _now);
            _congestion.Send(Datagram, sentAt);
            _congestion.Land(Datagram);
            _congestion.Arrive(Datagram, sentAt, _now);
        }
    }

    /// <summary>RFC 9406: when they take an eighth longer than those before, packets wait somewhere, and the window grows four times as slowly; five rounds later, as after a loss.</summary>
    [Theory]
    [InlineData(80_000, 90_000, true)]
    [InlineData(80_000, 89_900, false)]
    [InlineData(10_000, 14_000, true)] // four milliseconds at the least
    [InlineData(10_000, 13_900, false)]
    [InlineData(400_000, 416_000, true)] // and sixteen at the most
    [InlineData(400_000, 415_900, false)]
    public void The_beginning_slows_down_before_anything_is_lost(int before, int after, bool isSlower)
    {
        TimeRound(before);
        TimeRound(before);
        TimeRound(after);
        long window = _congestion.Window;
        TimeRound(after);
        Assert.Equal(isSlower ? 3_000 : 12_000, _congestion.Window - window);
        for (int i = 0; i < 4; i++)
            TimeRound(after);
        window = _congestion.Window;
        TimeRound(after);
        Assert.InRange(_congestion.Window - window, isSlower ? 0 : 12_000, isSlower ? 1_000 : 12_000);
    }

    /// <summary>RFC 9406, 4.2: they were longer for another reason, and the beginning goes on.</summary>
    [Fact]
    public void The_beginning_goes_on_when_round_trips_are_short_again()
    {
        TimeRound(50_000);
        TimeRound(50_000);
        TimeRound(80_000);
        TimeRound(80_000);
        TimeRound(50_000);
        long window = _congestion.Window;
        for (int i = 0; i < 8; i++)
            TimeRound(50_000);
        Assert.Equal(8 * 12_000, _congestion.Window - window);
    }

    /// <summary>7.8: who has little to send learns nothing of what the path would carry.</summary>
    [Fact]
    public void A_window_that_is_not_used_does_not_grow()
    {
        _congestion.IsHeld = false;
        GoRound();
        Assert.Equal(12_000, _congestion.Window);
        _congestion.IsHeld = true;
        _congestion.Lose(_now, _now++);
        GoRound();
        long window = _congestion.Window;
        _congestion.IsHeld = false;
        for (int i = 0; i < 1000; i++)
            GoRound();
        Assert.Equal(window, _congestion.Window);
        _congestion.IsHeld = true;
        GoRound();
        Assert.InRange(_congestion.Window, window, window + 2 * Datagram); // the time that went by meanwhile does not count (RFC 9438, 4.2)
    }

    /// <summary>7.3.2: what left before the loss was known is of the same moment.</summary>
    [Fact]
    public void Losses_of_one_moment_count_once()
    {
        GoRound();
        long sentAt = _now;
        _now += 100_000;
        _congestion.Lose(sentAt, _now);
        Assert.Equal(24_000 * 7 / 10, _congestion.Window);
        _congestion.Lose(sentAt + 50_000, _now + 10_000);
        _congestion.Arrive(Datagram, sentAt + 50_000, _now + 10_000);
        Assert.Equal(24_000 * 7 / 10, _congestion.Window);
        _congestion.Lose(_now + 1, _now + 100_000);
        Assert.Equal(24_000 * 49 / 100, _congestion.Window);
        for (int i = 2; i < 20; i++)
            _congestion.Lose(_now + i * 100_000, _now + i * 100_000);
        Assert.Equal(2 * Datagram, _congestion.Window);
    }

    /// <summary>RFC 9438, 4.2: it comes back to where it was in K seconds, stays there for a time, and goes on beyond.</summary>
    [Fact]
    public void The_window_grows_back_as_a_cube()
    {
        for (int i = 0; i < 7; i++)
            GoRound();
        double before = _congestion.Window / (double)Datagram; // 1280 datagrams
        _congestion.Lose(_now, _now);
        double untilPlateau = Math.Cbrt(before * 0.3 / 0.4); // 9.86 s
        _now += 1;
        GoRound();
        long since = _now;
        double At(double seconds) => (0.4 * Math.Pow(seconds - untilPlateau, 3) + before) * Datagram;
        for (int i = 0; i < 150; i++)
        {
            GoRound();
            double elapsed = (_now - since) / 1_000_000.0;
            Assert.InRange(_congestion.Window / At(elapsed), 0.97, 1.03);
        }

        Assert.True(_congestion.Window > 1.03 * before * Datagram);
    }

    /// <summary>RFC 9438, 4.3: over a short path the cube is slow, and Reno is not left behind: about a datagram more each two round trips, and then each one.</summary>
    [Fact]
    public void A_short_path_grows_as_Reno_does()
    {
        for (int i = 0; i < 3; i++)
            GoRound(1_000);
        _congestion.Lose(_now, _now); // of 80 datagrams, 56
        _now += 1;
        for (int i = 0; i < 40; i++)
            GoRound(1_000);
        Assert.InRange(_congestion.Window / Datagram, 56 + 40 * 0.50, 56 + 40 * 0.55);
        for (int i = 0; i < 100; i++)
            GoRound(1_000);
        Assert.InRange(_congestion.Window / Datagram, 80 + 90, 80 + 100);
    }

    /// <summary>RFC 9438, 4.7: who had less than before leaves more to the others, that must have come.</summary>
    [Fact]
    public void A_second_loss_lowers_the_plateau()
    {
        for (int i = 0; i < 6; i++)
            GoRound();
        long first = _congestion.Window;
        _congestion.Lose(_now, _now++);
        long second = _congestion.Window;
        _congestion.Lose(_now, _now++);
        Assert.Equal(second * 0.7, _congestion.Window, 1.0);
        for (int i = 0; i < 80; i++)
            GoRound();
        Assert.InRange(_congestion.Window, second * 0.80, second * 0.90); // 8 s later it stays about 0.85 of the second, and does not go for the first
        Assert.True(_congestion.Window < first * 0.7);
    }

    /// <summary>7.6: after a long time without anything, all begins again, up to where it was half trusted.</summary>
    [Fact]
    public void A_path_that_was_lost_begins_again()
    {
        for (int i = 0; i < 5; i++)
            GoRound();
        _congestion.Lose(_now, _now);
        long threshold = _congestion.Window;
        _congestion.Restart(_now++);
        Assert.Equal(2 * Datagram, _congestion.Window);
        for (int i = 0; i < 7; i++)
            GoRound();
        Assert.True(_congestion.Window >= threshold);
        long there = _congestion.Window;
        GoRound();
        Assert.InRange(_congestion.Window, there, there + 2 * Datagram);
    }

    // ---- The pace ------------------------------------------------------------------------------------------------

    /// <summary>7.7: ten datagrams leave together, and the others over the round trip, a little faster than that to use all of the window.</summary>
    [Fact]
    public void A_window_leaves_over_a_round_trip()
    {
        for (int i = 0; i < 4; i++)
            GoRound();
        _congestion.Lose(_now, _now); // 160 datagrams, now 112, of 100 ms
        _now += 1_000_000;
        int together = 0;
        for (; _congestion.MaySend(_now); together++)
            _congestion.Send(Datagram, _now);
        Assert.Equal(10, together);
        long from = _now;
        int count = together;
        while (_congestion.Flying + Datagram <= _congestion.Window)
        {
            Assert.False(_congestion.MaySend(_now));
            _now = _congestion.MaySendAt(_now);
            Assert.InRange(_now - from, 1, 1_000_000);
            for (; _congestion.MaySend(_now); count++)
                _congestion.Send(Datagram, _now);
        }

        Assert.Equal(112, count);
        Assert.InRange(_now - from, 72_000, 82_000); // 102 of them, 1.25 times as fast as 112 in 100 ms
        Assert.Equal(long.MaxValue, _congestion.MaySendAt(_now)); // only what comes makes room now
    }
}
