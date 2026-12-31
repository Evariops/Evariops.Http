using Evariops.Http.Buffers;

namespace Evariops.Http.Hosting;

/// <summary>What is waited for of a client, and for how long already: a connection has one, and each stream of HTTP/3 has its own.</summary>
internal struct Patience
{
    private const int ForHead = 30, ForBody = 5, ForRoom = 60, ForRest = 5;
    private const int WhenShort = 5; // in the place of ForRoom, once there is little memory left for what clients leave to the server
    private const int LeastBytesPerSecond = 240;

    /// <summary>So many seconds, a part of one being one: that is how time is counted here.</summary>
    public static int SecondsOf(TimeSpan time) => time == Timeout.InfiniteTimeSpan ? int.MaxValue : (int)Math.Min(Math.Ceiling(time.TotalSeconds), int.MaxValue);

    private int _seconds;
    private int _bodySeconds; // spent waiting for the body of this request
    private long _bodyBytes;  // that came meanwhile
    private long _filled;     // of a body that the kernel puts where it goes, by the last look

    public ConnectionWatch.For What { get; private set; }

    public void Waits(ConnectionWatch.For what)
    {
        if (what == ConnectionWatch.For.Head && What == what)
            return; // the time goes on
        What = what;
        _seconds = 0;
        _filled = 0;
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
        ConnectionWatch.For.Head => IsHeadLate(seconds),
        ConnectionWatch.For.Room => IsStuck(seconds),
        ConnectionWatch.For.More => seconds > ForRoom,
        ConnectionWatch.For.Rest => seconds > ForRest,
        ConnectionWatch.For.Body or ConnectionWatch.For.RestOfMessage => IsBodyLate(++_bodySeconds, _bodyBytes) || IsStuck(seconds),
        _ => what == ConnectionWatch.For.End,
    };

    /// <summary>The same of a body that the kernel puts where it goes (<see cref="ConnectionWatch.For.Fill"/>): it is one wait, however large it is, and so it is told how much has <paramref name="come"/> of it by now.</summary>
    public bool IsFillLate(long come)
    {
        if (come != _filled)
            (_filled, _seconds) = (come, 0);
        return IsBodyLate(++_bodySeconds, _bodyBytes + come) || IsStuck(_seconds);
    }

    /// <summary>Whether a head that has begun for so long is to be waited for no more.</summary>
    public static bool IsHeadLate(int seconds) => seconds > ForHead;

    /// <summary>Whether nothing at all has come, or was taken, for too long. What came before does not count: a client that sent a lot at once would have hours.</summary>
    public static bool IsStuck(int seconds) => seconds > (HeldBytes.IsShort ? WhenShort : ForRoom);

    /// <summary>Whether somebody was given all the time that there is, and is judged by what it has done of it.</summary>
    public static bool IsLong(int seconds) => seconds > ForRoom;

    /// <summary>Whether so many bytes of a body are too few, for the seconds that were spent waiting for it.</summary>
    public static bool IsBodyLate(int seconds, long bytes) => seconds > ForBody && bytes < (long)seconds * LeastBytesPerSecond;
}

/// <summary>
/// How a client takes what it is sent, looked at once a second while that waits. A large response is one wait, however long it is: a client that goes on taking it is served, and one that takes nothing, or next to
/// nothing, is not.
/// </summary>
internal struct Taking
{
    private const int LeastBytesPerSecond = 240; // that of a body, and of Kestrel
    private const int LeastUnseen = 4096;        // the same, where nobody tells what was taken: silence looks like patience there, and a client has the memory for as long

    private bool _isNew;
    private long _waits, _from, _then;
    private int _still; // seconds without a byte

    /// <summary>So many bytes wait from now on, more or less.</summary>
    public void Begins(long bytes) => (_isNew, _waits) = (true, bytes);

    /// <summary>One second more.</summary>
    /// <param name="seconds">How many it has been.</param>
    /// <param name="taken">The bytes that the client has taken since it is there, or -1: that is not known.</param>
    /// <returns>Whether that is enough.</returns>
    public bool IsLate(int seconds, long taken)
    {
        if (taken < 0)
            return Patience.IsStuck(seconds) && (Buffers.HeldBytes.IsShort || seconds > _waits / LeastUnseen);
        if (_isNew)
            (_isNew, _from, _then, _still) = (false, taken, taken, 0);
        _still = taken == _then ? _still + 1 : 0;
        _then = taken;
        return Patience.IsStuck(_still) || (Patience.IsLong(seconds) && taken - _from < (long)seconds * LeastBytesPerSecond);
    }
}
