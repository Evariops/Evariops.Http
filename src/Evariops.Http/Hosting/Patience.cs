namespace Evariops.Http.Hosting;

/// <summary>What is waited for of a client, and for how long already: a connection has one, and each stream of HTTP/3 has its own.</summary>
internal struct Patience
{
    private const int ForHead = 30, ForBody = 5, ForRoom = 60, ForRest = 5;
    private const int LeastBytesPerSecond = 240;

    private int _seconds;
    private int _bodySeconds; // spent waiting for the body of this request
    private long _bodyBytes;  // that came meanwhile

    public ConnectionWatch.For What { get; private set; }

    public void Waits(ConnectionWatch.For what)
    {
        if (what == ConnectionWatch.For.Head && What == what)
            return; // the time goes on
        What = what;
        _seconds = 0;
    }

    /// <summary>
    /// The body of another request is waited for. Its speed is that of all the time that is spent waiting for it (<see cref="ConnectionWatch.For.Body"/>):
    /// one that comes byte after byte is too slow, and what the handler does between two pieces does not count.
    /// </summary>
    public void BodyBegins()
    {
        _bodySeconds = 0;
        _bodyBytes = 0;
    }

    public void Received(long bytes) => _bodyBytes += bytes;

    /// <summary>One second more. Gives how many it has been.</summary>
    public int Pass() => ++_seconds;

    /// <summary>Whether a client that was waited for so long is too slow. Asked once for each second.</summary>
    public bool IsLate(ConnectionWatch.For what, int seconds) => what switch
    {
        ConnectionWatch.For.Head => seconds > ForHead,
        ConnectionWatch.For.Room => seconds > ForRoom,
        ConnectionWatch.For.Rest => seconds > ForRest,
        ConnectionWatch.For.Body => ++_bodySeconds > ForBody && _bodyBytes < (long)_bodySeconds * LeastBytesPerSecond,
        _ => false,
    };
}
