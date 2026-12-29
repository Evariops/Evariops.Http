namespace Evariops.Http.Quic;

/// <summary>
/// How much may be on its way to the client at a time, for the path to carry it: more and more while all of it comes, and less when some does not. It grows as RFC 9438
/// (CUBIC) has it, which is what TCP does nearly everywhere. What may leave does so over the time of a round trip, and not all at once (RFC 9002, 7).
/// </summary>
/// <param name="path">How long that is.</param>
internal sealed class Congestion(RoundTrip path)
{
    /// <summary>The bytes of a datagram, those that a connection begins with, and the fewest.</summary>
    public const int Datagram = QuicLink.LeastDatagram, FirstWindow = 10 * Datagram, LeastWindow = 2 * Datagram;

    private const double Growth = 0.4, Kept = 0.7;                         // C and beta of the RFC
    private const double Friendly = 3 * (1 - Kept) / (1 + Kept);           // what makes it fair to Reno
    private const double Second = 1_000_000;
    private const double FasterAtFirst = 2, Faster = 1.25;                 // than the window in a round trip, for it to be used whole
    private const int Slower = 4, MostSlowRounds = 5, LeastTimed = 8;      // of RFC 9406, and the round trips that tell something of a round
    private const int Tick = 2 * RoundTrip.Granularity;                    // what leaves at once lasts for that long at least

    private double _window = FirstWindow, _threshold = double.PositiveInfinity;
    private long _reducedAt = long.MinValue;

    // The beginning, until the queue of the path fills, which it does before anything is lost (RFC 9406): the least round trip of this round, and of the one before
    private long _roundSince, _leastNow = long.MaxValue, _leastBefore = long.MaxValue, _leastWhenSlowed;
    private int _timed, _slowRounds = -1;

    // Since it was last reduced: where it was then, and how it goes back there and beyond
    private double _most, _before, _plateau, _friendly, _untilPlateau;
    private long _since = long.MinValue;

    // What may leave at once
    private double _allowance = FirstWindow;
    private long _allowanceAt;

    /// <summary>The bytes that may be on their way.</summary>
    public long Window => (long)_window;

    /// <summary>Those that are.</summary>
    public long Flying { get; private set; }

    /// <summary>Whether there is more to send than this allows. If not, that all of it comes says nothing of what the path would carry (RFC 9002, 7.8).</summary>
    public bool IsHeld { get; set; }

    private bool IsFirst => _window < _threshold;

    private double PerMicrosecond => (IsFirst ? FasterAtFirst : Faster) * _window / path.Smoothed;

    // ---- What leaves ------------------------------------------------------------------------------------------------

    /// <summary>Whether another datagram may leave now.</summary>
    public bool MaySend(long now) => Flying + Datagram <= _window && Allowance(now) >= Datagram;

    /// <summary>When it may, if nothing comes until then. Not before some time, for a few to leave together.</summary>
    public long MaySendAt(long now) => Flying + Datagram > _window ? long.MaxValue : now + Math.Max(RoundTrip.Granularity, (long)Math.Ceiling((Datagram - Allowance(now)) / PerMicrosecond));

    private double Allowance(long now)
    {
        double rate = PerMicrosecond;
        return Math.Min(Math.Max(FirstWindow, rate * Tick), _allowance + rate * (now - _allowanceAt));
    }

    public void Send(int size, long now)
    {
        (_allowance, _allowanceAt) = (Math.Max(0, Allowance(now) - size), now);
        Flying += size;
    }

    // ---- What comes of it ---------------------------------------------------------------------------------------------

    /// <summary>So many bytes are not on their way any more, whatever became of them.</summary>
    public void Land(long size) => Flying -= size;

    /// <summary>
    /// A round trip was timed. At the beginning, that they take longer than those of the round before says that packets wait somewhere: from there on the window grows slowly,
    /// and after some rounds as it does after a loss. If it was for another reason, they are as short as before soon.
    /// </summary>
    /// <param name="sentAt">When the packet left that came.</param>
    /// <param name="now">The time.</param>
    public void Time(long sentAt, long now)
    {
        if (_threshold < double.PositiveInfinity)
            return;
        if (sentAt >= _roundSince)
        {
            (_leastBefore, _leastNow, _timed, _roundSince) = (_leastNow, long.MaxValue, 0, now);
            if (_slowRounds >= 0 && ++_slowRounds > MostSlowRounds)
            {
                _threshold = _window;
                return;
            }
        }

        _leastNow = Math.Min(_leastNow, path.Latest);
        if (++_timed < LeastTimed)
            return;
        if (_slowRounds < 0 && _leastBefore != long.MaxValue && _leastNow >= _leastBefore + Math.Clamp(_leastBefore / 8, 4_000, 16_000))
            (_slowRounds, _leastWhenSlowed) = (0, _leastNow);
        else if (_leastNow < _leastWhenSlowed)
            _slowRounds = -1;
    }

    /// <summary>A packet has come.</summary>
    public void Arrive(int size, long sentAt, long now)
    {
        if (!IsHeld)
        {
            _since = long.MinValue; // the time that goes by does not count
            return;
        }

        if (sentAt <= _reducedAt)
            return;
        if (IsFirst)
            _window += _slowRounds >= 0 ? size / (double)Slower : size;
        else
            Grow(size, now);
    }

    private void Grow(int size, long now)
    {
        if (_since == long.MinValue)
        {
            _since = now;
            _plateau = Math.Max(_most, _window);
            _untilPlateau = Math.Cbrt((_plateau - _window) / Datagram / Growth);
            _friendly = _window;
        }

        double elapsed = (now - _since) / Second;
        _friendly += (_friendly >= _before ? 1 : Friendly) * Datagram * size / _window;
        if (Cubic(elapsed) < _friendly)
            _window = Math.Max(_window, _friendly);
        else
            _window += (Math.Clamp(Cubic(elapsed + path.Smoothed / Second), _window, 1.5 * _window) - _window) * size / _window;
    }

    private double Cubic(double elapsed)
    {
        double from = elapsed - _untilPlateau;
        return _plateau + Growth * from * from * from * Datagram;
    }

    /// <summary>A packet did not come. All of those that left before this was known are one bad moment.</summary>
    public void Lose(long sentAt, long now)
    {
        if (sentAt <= _reducedAt)
            return;
        _most = _window < _most ? _window * (1 + Kept) / 2 : _window; // when it was less than before, somebody else is there: he is left more
        _before = _window;
        _threshold = _window = Math.Max(_window * Kept, LeastWindow);
        (_reducedAt, _since) = (now, long.MinValue);
    }

    /// <summary>Nothing came for long: what was known of the path is worth nothing (RFC 9002, 7.6), and what left before now says nothing of it either.</summary>
    public void Restart(long now)
    {
        _window = LeastWindow;
        _most = 0;
        (_reducedAt, _since) = (now, long.MinValue);
    }
}
