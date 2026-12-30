namespace Evariops.Http.Quic;

/// <summary>What a datagram says to routers, and they on it (ECN, RFC 3168). The values are those of its two bits.</summary>
internal enum Mark : byte
{
    None,
    Capable1,
    Capable,
    Congested, // a router fills up, and has marked it where it would have dropped another
}

/// <summary>What the client tells of the marks of the packets that it has (RFC 9000, 19.3.2): how many of each, since the connection began.</summary>
internal readonly record struct MarksTold(long Capable, long Capable1, long Congested);

/// <summary>
/// Whether routers may mark the packets of this server (RFC 9000, 13.4.2). Not every network lets the marks through, and some drop what has them: the first packets find out, and
/// none is marked any more once what the client tells of them cannot be.
/// </summary>
/// <param name="isThere">Whether whoever carries the datagrams can.</param>
internal sealed class Marks(bool isThere)
{
    private const int MostTried = 10; // packets, before the client has told of any

    private enum State
    {
        Trying,
        Waiting, // enough were sent to know: none is until the client tells of them
        Works,
        Fails,
    }

    private readonly long[] _sent = new long[3];
    private readonly MarksTold[] _told = new MarksTold[3];
    private State _state = isThere ? State.Trying : State.Fails;
    private int _tried;

    /// <summary>Whether the next datagram says that it may be marked.</summary>
    public bool IsOn => _state is State.Trying or State.Works;

    /// <summary>A packet leaves in a datagram that says so.</summary>
    public void Send(int space)
    {
        _sent[space]++;
        if (_state == State.Trying && ++_tried == MostTried)
            _state = State.Waiting;
    }

    /// <summary>Nothing comes from the client: it may be for that.</summary>
    /// <param name="isAgain">Whether that is not the first time in a row: then it may be so even where marks have got through, for the client may have gone elsewhere since.</param>
    public void Doubt(bool isAgain) => _state = _state == State.Trying || (_state == State.Works && isAgain) ? State.Waiting : _state;

    /// <summary>The client is elsewhere, and the way there is another.</summary>
    public void Restart()
    {
        if (isThere)
            (_state, _tried) = (State.Trying, 0);
    }

    /// <summary>The client has packets that it had not, the last one among them. Gives whether routers have marked some since.</summary>
    /// <param name="space">Of which row.</param>
    /// <param name="arrived">How many of them left in a datagram that said that it may be marked.</param>
    /// <param name="told">What it tells of all of them, or null: nothing.</param>
    public bool Take(int space, int arrived, MarksTold? told)
    {
        if (_state == State.Fails)
            return false;
        if (told is not { } now)
        {
            _state = arrived > 0 ? State.Fails : _state; // it does not see them, or does not say so
            return false;
        }

        MarksTold before = _told[space];
        long capable = now.Capable - before.Capable, congested = now.Congested - before.Congested;
        if (capable < 0 || congested < 0 || capable + congested < arrived || now.Capable + now.Congested > _sent[space] || now.Capable1 > 0)
        {
            _state = State.Fails; // somebody on the way changes them
            return false;
        }

        _told[space] = now;
        if (arrived > 0)
            _state = State.Works;
        return congested > 0;
    }
}
