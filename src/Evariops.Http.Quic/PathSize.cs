namespace Evariops.Http.Quic;

/// <summary>
/// How large the datagrams are that the path takes. Each takes those of <see cref="QuicLink.LeastDatagram"/> bytes, and most take more: larger ones are tried, one at a time, which hold nothing that the client
/// would miss (RFC 9000, 14.3; RFC 8899). A datagram costs nearly the same whatever it holds, here, on its way and at the client's: who is sent much has the fewer of them.
/// </summary>
internal sealed class PathSize
{
    /// <summary>The largest that is tried: four of them leave together.</summary>
    public const int Most = 16_200;

    private const int Worth = 10;               // full ones that left, before a larger one is tried: who is sent little gains nothing by it
    private const int MostTries = 3;            // of a size that links between networks have: one may be lost by chance
    private const int MostDoubts = 3;           // times that some were lost, and none has come since
    private const long TryAgainAfter = 600_000_000; // microseconds (RFC 8899, 5.1.1)

    /// <summary>What usual links leave once IPv6 and UDP have had their part: the narrowest that there may be, two kinds of tunnels, Ethernet, that of data centres, and a client on this machine.</summary>
    private static ReadOnlySpan<ushort> Usual => [1280 - 48, 1420 - 48, 1460 - 48, 1500 - 48, 9000 - 48, Most];

    private const int BetweenNetworks = 4; // the first of those

    // Of the usual ones: how many the client takes, how many the path is known to take, and from which one on it is known not to
    private int _allowed, _taken, _tooLarge;
    private int _full, _tries, _doubts;
    private long _againAt = long.MaxValue, _doubtedAt = long.MinValue;

    /// <summary>The bytes of those that are sent.</summary>
    public int Value { get; private set; } = QuicLink.LeastDatagram;

    /// <summary>The number of the packet that is on its way to find out whether a larger one gets there, or none.</summary>
    public long Asked { get; private set; } = PacketNumber.None;

    /// <summary>The client has said how much it takes. Nothing is tried before.</summary>
    public void Allow(long most)
    {
        while (_allowed < Usual.Length && Usual[_allowed] <= most)
            _allowed++;
        _tooLarge = _allowed;
    }

    /// <summary>A datagram left that was full.</summary>
    public void Fill() => _full = Math.Min(_full + 1, Worth);

    /// <summary>What is to be tried now, of so many bytes at the most, or 0.</summary>
    public int Next(int most, long now)
    {
        if (_full < Worth || Asked != PacketNumber.None)
            return 0;
        if (_taken == _tooLarge)
        {
            if (_againAt == long.MaxValue && _taken < _allowed)
                _againAt = now + TryAgainAfter; // another way may be taken by then, that is wider
            if (now < _againAt)
                return 0;
            (_tooLarge, _againAt) = (_allowed, long.MaxValue);
        }

        int next = Usual[Middle];
        return next <= most ? next : 0;
    }

    private int Middle => (_taken + _tooLarge) / 2;

    /// <summary>It leaves, as the packet of that number.</summary>
    public void Ask(long number) => Asked = number;

    /// <summary>A packet came that was in a larger datagram than every path takes. Gives whether those that follow may be larger than they were.</summary>
    public bool Arrive(long number)
    {
        _doubts = 0;
        if (number != Asked)
            return false;
        Value = Usual[Middle];
        (_taken, _tries, Asked) = (Middle + 1, 0, PacketNumber.None);
        return true;
    }

    /// <summary>The one that was tried is lost: that says nothing of how full the path is (RFC 9000, 14.4).</summary>
    public void Lose()
    {
        Asked = PacketNumber.None;
        if (++_tries < (Middle < BetweenNetworks ? MostTries : 1))
            return;
        (_tooLarge, _tries) = (Middle, 0);
    }

    /// <summary>
    /// Others were lost that are larger than what every path takes, or nothing is heard of them. Gives whether the path does not take them any more, as far as can be told: those that follow are smaller. Those that
    /// left before the last time that there was a doubt are of the same bad moment.
    /// </summary>
    /// <param name="sentAt">When the last of them left.</param>
    /// <param name="now">The time.</param>
    public bool Doubt(long sentAt, long now)
    {
        if (_taken == 0 || sentAt <= _doubtedAt)
            return false;
        _doubtedAt = now;
        if (++_doubts < MostDoubts)
            return false;
        int tooLarge = _taken - 1;
        Restart();
        _tooLarge = tooLarge;
        return true;
    }

    /// <summary>The path is another.</summary>
    public void Restart()
    {
        (Value, Asked, _againAt) = (QuicLink.LeastDatagram, PacketNumber.None, long.MaxValue);
        (_taken, _tooLarge, _full, _tries, _doubts) = (0, _allowed, 0, 0, 0);
    }
}
