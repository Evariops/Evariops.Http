using System.IO.Pipelines;

namespace Evariops.Http.Hosting;

/// <summary>
/// What a host gives the engine beside the bytes of a connection: how to cut it, and when the server stops. The host asks it once a second
/// (<see cref="Look"/>) whether the client is late: what the connection waits for, and for how long it may, are known here.
/// </summary>
public abstract class ConnectionWatch
{
    internal enum For
    {
        /// <summary>Nothing of its client's.</summary>
        Nothing,

        /// <summary>The next request.</summary>
        Request,

        /// <summary>The rest of a head: from its first byte on, however many come.</summary>
        Head,

        /// <summary>A body, which has to come at some speed.</summary>
        Body,

        /// <summary>A client that reads its responses.</summary>
        Room,
    }

    private const int ForRequest = 130, ForHead = 30, ForBody = 5, ForRoom = 60;
    private const int LeastBytesPerSecond = 240;

    private readonly PipeReader _received;
    private readonly CancellationToken _stopping;
    private For _for;
    private int _seconds;
    private long _bytes;

    /// <summary>Watches a connection.</summary>
    /// <param name="received">What the client sends, as it comes from the network. A read that waits there is cancelled when the server stops.</param>
    /// <param name="stopping">Cancelled when the server stops: the connection ends after the request that it serves.</param>
    protected ConnectionWatch(PipeReader received, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(received);
        _received = received;
        _stopping = stopping;
    }

    /// <summary>Cuts the connection, without a word to the client.</summary>
    /// <param name="reason">Why, for the logs of the host.</param>
    protected internal abstract void Abort(string reason);

    /// <summary>
    /// Asked once a second of a connection that waits for several things at once: whether it waits for its client, which has neither sent nor taken
    /// a byte since the last time.
    /// </summary>
    internal Func<bool>? IsStalled { get; set; }

    private int _stalled;

    /// <summary>Whether the server stops: a connection ends after the request that it serves.</summary>
    internal bool IsStopping => _stopping.IsCancellationRequested;

    /// <summary>
    /// Whether the engine ends the connection on what its client may still be sending. A socket that is closed on such bytes resets the connection,
    /// and the client may lose a response that it has not read yet: the one that refuses its body, for instance.
    /// </summary>
    internal bool ClientStillSends { get; set; }

    internal void Waits(For what)
    {
        if (what is For.Head or For.Body && _for == what)
            return; // the time goes on
        _for = what;
        _seconds = 0;
        _bytes = 0;
    }

    internal void Received(long bytes) => _bytes += bytes;

    /// <summary>Cuts the connection if its client is late. The host calls this once a second, from the time it made this until the connection ends.</summary>
    public void Look()
    {
        For what = _for;
        if (IsStopping && what == For.Request)
        {
            _received.CancelPendingRead();
            return;
        }

        _stalled = IsStalled?.Invoke() == true ? _stalled + 1 : 0;
        int seconds = ++_seconds;
        bool isLate = what switch
        {
            For.Request => seconds > ForRequest,
            For.Head => seconds > ForHead,
            For.Room => seconds > ForRoom,
            For.Body => seconds > ForBody && _bytes < (long)seconds * LeastBytesPerSecond,
            _ => false,
        };
        if (isLate || _stalled > ForRoom)
            Abort("The client is too slow.");
    }
}
