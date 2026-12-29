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

        /// <summary>A message, which may never come: only the server that stops ends that.</summary>
        Message,
    }

    private const int ForRequest = 130, ForHead = 30, ForBody = 5, ForRoom = 60;
    private const int LeastBytesPerSecond = 240;

    private readonly PipeReader _received;
    private readonly CancellationToken _stopping;
    private For _for;
    private int _seconds;
    private int _bodySeconds; // spent waiting for the body of this request
    private long _bodyBytes;  // that came meanwhile
    private For _answer;      // of WaitsFor, and for how many seconds it has been the same
    private int _answerSeconds;
    private bool _hasToldStop;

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
    /// Asked once a second of a connection that does several things at once: what it waits for, all of them together. That is a request when there is
    /// none, and room when nothing goes on for want of its client, which has neither sent nor taken a byte since the last time.
    /// </summary>
    internal Func<For>? WaitsFor { get; set; }

    /// <summary>Whether the server stops: a connection ends after the request that it serves.</summary>
    internal bool IsStopping => _stopping.IsCancellationRequested;

    /// <summary>
    /// Whether the engine ends the connection on what its client may still be sending. A socket that is closed on such bytes resets the connection,
    /// and the client may lose a response that it has not read yet: the one that refuses its body, for instance.
    /// </summary>
    internal bool ClientStillSends { get; set; }

    internal void Waits(For what)
    {
        if (what == For.Head && _for == what)
            return; // the time goes on
        _for = what;
        _seconds = 0;
    }

    /// <summary>
    /// The body of another request is waited for. Its speed is that of all the time that is spent waiting for it (<see cref="For.Body"/>): one that comes
    /// byte after byte is too slow, and what the handler does between two pieces does not count.
    /// </summary>
    internal void BodyBegins()
    {
        _bodySeconds = 0;
        _bodyBytes = 0;
    }

    internal void Received(long bytes) => _bodyBytes += bytes;

    /// <summary>Cuts the connection if its client is late. The host calls this once a second, from the time it made this until the connection ends.</summary>
    public void Look()
    {
        For what = _for;
        int seconds = ++_seconds;
        if (WaitsFor is { } asked)
        {
            For answer = asked();
            _answerSeconds = answer == _answer ? _answerSeconds + 1 : 1;
            _answer = answer;
            if (what == For.Nothing)
                (what, seconds) = (answer, _answerSeconds);
        }

        // Its read ends, and it sees why: it tells its client and ends. One that serves requests all the time is told of the stop too, once
        if (IsStopping && (what is For.Request or For.Message || (WaitsFor is not null && !_hasToldStop)))
        {
            _hasToldStop = true;
            _received.CancelPendingRead();
            return;
        }

        switch (what)
        {
            case For.Request when seconds > ForRequest:
                _received.CancelPendingRead(); // nothing is under way: it ends as it does when the server stops
                break;
            case For.Head when seconds > ForHead:
            case For.Room when seconds > ForRoom:
            case For.Body when ++_bodySeconds > ForBody && _bodyBytes < (long)_bodySeconds * LeastBytesPerSecond:
                Abort("The client is too slow.");
                break;
        }
    }
}
