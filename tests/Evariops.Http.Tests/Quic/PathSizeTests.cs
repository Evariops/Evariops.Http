using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>How large a datagram may be, and how that is found out (RFC 9000, 14.3; RFC 8899).</summary>
public sealed class PathSizeTests
{
    private const long Minute = 60_000_000;

    private readonly PathSize _size = new();
    private long _now = 1_000_000, _number = 100;

    /// <summary>What is tried now, or 0.</summary>
    private int Next(int most = 60_000) => _size.Next(most, _now);

    /// <summary>Some are lost that left since the last time that this was so.</summary>
    private bool Doubt() => _size.Doubt(++_now, ++_now);

    private void Fill(int count = 10)
    {
        for (int i = 0; i < count; i++)
            _size.Fill();
    }

    /// <summary>Everything that is tried, over a path that takes so much, until nothing is any more.</summary>
    private List<int> Search(int carries)
    {
        var tried = new List<int>();
        for (int next; (next = Next()) > 0;)
        {
            Assert.InRange(next, _size.Value + 1, PathSize.Most);
            tried.Add(next);
            _size.Ask(++_number);
            Assert.Equal(0, Next()); // one at a time
            if (next <= carries)
                Assert.True(_size.Arrive(_number));
            else
                _size.Lose();
            Assert.Equal(PacketNumber.None, _size.Asked);
        }

        return tried;
    }

    /// <summary>The largest of those that usual links have is found in a few steps. What no link between networks has is tried once.</summary>
    [Theory]
    [InlineData(1_200, 1_200, new[] { 1452, 1452, 1452, 1372, 1372, 1372, 1232, 1232, 1232 })]
    [InlineData(1_240, 1_232, new[] { 1452, 1452, 1452, 1372, 1372, 1372, 1232 })]
    [InlineData(1_380, 1_372, new[] { 1452, 1452, 1452, 1372, 1412, 1412, 1412 })]
    [InlineData(1_444, 1_412, new[] { 1452, 1452, 1452, 1372, 1412 })]
    [InlineData(1_472, 1_452, new[] { 1452, 16_200, 8952 })]
    [InlineData(8_972, 8_952, new[] { 1452, 16_200, 8952 })]
    [InlineData(65_507, 16_200, new[] { 1452, 16_200 })]
    public void The_largest_that_gets_there_is_found(int carries, int found, int[] tried)
    {
        _size.Allow(65_527);
        Assert.Equal((1200, 0), (_size.Value, Next()));
        Fill();
        Assert.Equal(tried, Search(carries));
        Assert.Equal(found, _size.Value);
    }

    /// <summary>A client says what it has room for, whatever the path takes (RFC 9000, 18.2).</summary>
    [Theory]
    [InlineData(1_200, 1_200)]
    [InlineData(1_231, 1_200)]
    [InlineData(1_232, 1_232)]
    [InlineData(1_472, 1_452)]
    [InlineData(16_199, 8_952)]
    [InlineData(long.MaxValue, 16_200)]
    public void A_client_has_room_for_so_much(long allowed, int found)
    {
        Fill();
        Assert.Equal(0, Next()); // it has not said anything yet
        _size.Allow(allowed);
        Assert.All(Search(65_507), t => Assert.InRange(t, 1201, allowed));
        Assert.Equal(found, _size.Value);
    }

    /// <summary>Who is sent a few datagrams would pay for one more, and have nothing of it.</summary>
    [Fact]
    public void A_client_that_is_sent_little_is_left_alone()
    {
        _size.Allow(65_527);
        Fill(9);
        Assert.Equal(0, Next());
        Fill(1);
        Assert.Equal(0, Next(most: 1_451)); // there is no room for it
        Assert.Equal(1_452, Next(most: 1_452));
    }

    /// <summary>One that was given up may still come, and says nothing then.</summary>
    [Fact]
    public void One_that_was_lost_changes_nothing_when_it_comes()
    {
        _size.Allow(65_527);
        Fill();
        _size.Ask(7);
        _size.Lose();
        Assert.False(_size.Arrive(7));
        Assert.Equal((1200, 1452), (_size.Value, Next()));
    }

    /// <summary>RFC 8899, 5.1.1: after some time the way may be another, and what did not get there is tried again. What did is not.</summary>
    [Fact]
    public void It_is_tried_again_after_a_while()
    {
        _size.Allow(65_527);
        Fill();
        Search(1_500);
        Assert.Equal(0, Next());
        _now += 10 * Minute - 1;
        Assert.Equal(0, Next());
        _now++;
        Assert.Equal([16_200, 8_952], Search(1_500));
        _now += 10 * Minute;
        Assert.Equal([16_200], Search(20_000));
        _now += 100 * Minute;
        Assert.Equal((0, 16_200), (Next(), _size.Value)); // there is nothing more to find out
    }

    /// <summary>RFC 8899, 4.3: the way changed, and the large ones are lost, each time. Smaller ones are sent, and what is between is found out again.</summary>
    [Fact]
    public void A_path_that_takes_them_no_more_is_found_out()
    {
        _size.Allow(65_527);
        Fill();
        Search(1_500);
        Assert.False(Doubt());
        Assert.False(Doubt());
        Assert.False(_size.Arrive(++_number)); // one of them comes: the others were lost by chance
        Assert.False(Doubt());
        Assert.False(Doubt());
        Assert.Equal(1_452, _size.Value);
        Assert.True(Doubt());
        Assert.Equal((1_200, 0), (_size.Value, Next()));
        Fill();
        Assert.Equal([1_372, 1_412, 1_412, 1_412], Search(1_400));
        for (int i = 0; i < 2; i++)
            Assert.False(Doubt());
        Assert.True(Doubt());
        Assert.False(Doubt() || Doubt() || Doubt() || Doubt()); // no path takes less
        Assert.Equal(1_200, _size.Value);
    }

    /// <summary>The one that is on its way when the size is given up says nothing of what is tried after it.</summary>
    [Fact]
    public void What_was_tried_before_is_not_taken_for_what_is_tried_now()
    {
        _size.Allow(65_527);
        Fill();
        _size.Ask(1);
        _size.Arrive(1);
        _size.Ask(2);
        Assert.False(Doubt() || Doubt());
        Assert.True(Doubt());
        Assert.False(_size.Arrive(2));
        Assert.Equal(1_200, _size.Value);
    }

    /// <summary>Many that left together and are lost together are one bad moment, however many times one hears of it.</summary>
    [Fact]
    public void One_bad_moment_is_one()
    {
        _size.Allow(1_500);
        Fill();
        Search(1_500);
        for (int i = 1; i <= 10; i++)
            Assert.False(_size.Doubt(_now + i, _now + 20 + i));
        Assert.False(_size.Doubt(_now + 22, _now + 40));
        Assert.True(_size.Doubt(_now + 41, _now + 60));
    }

    [Fact]
    public void Another_path_is_another_matter()
    {
        _size.Allow(1_500);
        Fill();
        Search(1_400);
        Assert.Equal(1_372, _size.Value);
        _size.Restart();
        Assert.Equal((1_200, 0), (_size.Value, Next()));
        Fill();
        Search(1_500);
        Assert.Equal(1_452, _size.Value);
    }
}
