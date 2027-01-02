using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.IO.Rings.Network;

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

        /// <summary>The same, of one that the kernel puts where it goes: nothing is told before all of it is there, but by the kernel to who asks.</summary>
        Fill,

        /// <summary>A client that reads its responses. They are kept for it meanwhile: it has less time once there is little memory left.</summary>
        Room,

        /// <summary>One that goes on with what it streams, and leaves nothing with the server.</summary>
        More,

        /// <summary>The end of a body that nobody reads.</summary>
        Rest,

        /// <summary>A message, which may never come: whoever waits for it is woken now and then, to ask whether the client is still there (<see cref="ForMessage"/>).</summary>
        Message,

        /// <summary>The rest of a message that is large already, which has to come at some speed.</summary>
        RestOfMessage,

        /// <summary>Nothing any more: whoever serves the connection found that its client is late.</summary>
        End,
    }

    private readonly PipeReader? _received;
    private readonly CancellationToken _stopping;
    private Patience _patience;
    private For _answer; // of WaitsFor, and for how many seconds it has been the same
    private int _answerSeconds;
    private bool _hasToldStop;

    /// <summary>Watches a connection.</summary>
    /// <param name="received">What the client sends, as it comes from the network. A read that waits there is cancelled when the server stops.</param>
    /// <param name="stopping">Cancelled when the server stops: the connection ends after the request that it serves.</param>
    protected ConnectionWatch(PipeReader received, CancellationToken stopping)
        : this(stopping)
    {
        ArgumentNullException.ThrowIfNull(received);
        _received = received;
    }

    /// <summary>Watches a connection that is not of one row of bytes: what serves it says how it is told that it is to end (<see cref="Ends"/>).</summary>
    private protected ConnectionWatch(CancellationToken stopping) => _stopping = stopping;

    /// <summary>Where the client is, or null: it has left already, or the host does not say.</summary>
    public virtual IPEndPoint? Client => null;

    /// <summary>
    /// Cancelled once nothing more is received, though nobody reads: the client has ended its side or left, or the connection was cut. A host that cannot tell leaves it as it is, and handlers over HTTP/1.1 do not
    /// hear of clients that leave (<see cref="Exchange.ClientLeft"/>). Over the other versions, that is seen without it.
    /// </summary>
    public virtual CancellationToken ClientLeft => default;

    /// <summary>What its client may ask: the defaults, unless the host says otherwise before the connection is served.</summary>
    public HttpServerLimits Limits { get; protected internal set; } = HttpServerLimits.Default;

    /// <summary>Whether what the server writes itself is compressed for who takes it so (<see cref="HttpServerOptions.CompressesResponses"/>).</summary>
    internal bool CompressesResponses { get; set; } = true;

    /// <summary>Whether a ring serves its requests: one that waits for a disk keeps every other connection of that ring waiting. Else a thread of the pool does, which may.</summary>
    internal virtual bool IsServedByRing => false;

    /// <summary>Whether the thread that asks is the one that is to serve them. What goes on by another for once is to come back, or it would stay there for as long as there is more to do.</summary>
    internal virtual bool IsHere => true;

    /// <summary>Over by the thread that is to serve requests, when it can be.</summary>
    internal virtual ValueTask ComeBackAsync() => default;

    /// <summary>The connection, when it is on a ring, whoever serves its requests: it sends memory from where it is, and receives where it is told to. Null when it is not.</summary>
    internal virtual IRingConnection? OnRing => null;

    /// <summary>
    /// A moment (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>) by which the request that is served had come: what was found out of the system after it was so while its client waited for the response, and is not
    /// asked again. <see cref="long.MaxValue"/>: nobody knows.
    /// </summary>
    internal virtual long CameBefore => long.MaxValue;

    /// <summary>What sends from where they are the bytes that go to <paramref name="output"/>, or null: they are to be written there.</summary>
    internal virtual ITakesPieces? PiecesTo(PipeWriter output) => output as ITakesPieces;

    /// <summary>When its client is one of these: it says whom each request is of.</summary>
    internal TrustedProxies? Proxies { get; set; }

    /// <summary>Whether the client came over TLS: that of the server, or that of a proxy which said so as the connection began.</summary>
    internal bool IsTls { get; set; }

    /// <summary>Where HTTP/3 is, as the first response of the connection tells it (RFC 7838, 3), or null: it is nowhere, or that was told.</summary>
    internal byte[]? Announces { get; set; }

    /// <summary>Who is told of what becomes of the connection and of its requests.</summary>
    internal Observer Observer { get; set; } = Observer.None;

    /// <summary>The failure that <see cref="Observer"/> was told of already: it ends the connection too.</summary>
    internal Exception? Told { get; set; }

    private ExecutionContext? _around; // what was around the connection as it began, before any handler had put something there

    /// <summary>
    /// Has a request served. This is the one way to a handler, and each begins with nothing around it but what the connection began with: what another has put around its own code, its user for one
    /// (<see cref="AsyncLocal{T}"/>), may still be there on this thread, and is of somebody else.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask Serve(Router router, ExchangeCore exchange)
    {
        if (ExecutionContext.Capture() != _around)
            GoBack();
        return Observer.Serve(router, exchange);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GoBack() => ExecutionContext.Restore(_around!);

    /// <summary>Has something done with that around it, whoever calls. What is around him is there again once this returns: he may be anybody, who has ended what a handler waited for.</summary>
    internal void Run(ContextCallback does, object of) => ExecutionContext.Run(_around!, does, of);

    /// <summary>It is served from here on.</summary>
    internal void Begins()
    {
        bool isSuppressed = ExecutionContext.IsFlowSuppressed(); // by its host: that is not told otherwise
        if (isSuppressed)
            ExecutionContext.RestoreFlow();
        _around = ExecutionContext.Capture();
        if (isSuppressed)
            ExecutionContext.SuppressFlow();
    }

    private static long s_lastId = DateTime.UtcNow.Ticks; // for those of another run to be others

    private string? _id;
    private int _requests;

    /// <summary>The name of the connection in the log, which it has once it is asked for.</summary>
    internal string Id => _id ?? Interlocked.CompareExchange(ref _id, string.Create(13, Interlocked.Increment(ref s_lastId), static (into, id) =>
    {
        for (int i = into.Length - 1; i >= 0; i--, id >>= 5)
            into[i] = "0123456789ABCDEFGHIJKLMNOPQRSTUV"[(int)(id & 31)];
    }), null) ?? _id;

    /// <summary>The name of its next request.</summary>
    internal string NextRequestId() => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Id}:{Interlocked.Increment(ref _requests):X8}");

    /// <summary>The same as <see cref="Abort"/>, that is counted.</summary>
    internal void Cut(string reason)
    {
        Observer.Cut(reason, Client);
        Abort(reason);
    }

    /// <summary>Cuts the connection, without a word to the client.</summary>
    /// <param name="reason">Why, for the logs of the host.</param>
    protected internal abstract void Abort(string reason);

    /// <summary>
    /// Asked once a second of a connection that does several things at once: what it waits for, all of them together. That is a request when there is
    /// none, and room when nothing goes on for want of its client, which has neither sent nor taken a byte since the last time.
    /// </summary>
    internal Func<For>? WaitsFor { get; set; }

    /// <summary>Has the connection end, for the server stops or nothing was asked for long. Unless it is told, the read that waits is cancelled.</summary>
    internal Action? Ends { get; set; }

    /// <summary>Whether the server stops: a connection ends after the request that it serves.</summary>
    internal bool IsStopping => _stopping.IsCancellationRequested;

    /// <summary>
    /// Whether the engine ends the connection on what its client may still be sending. A socket that is closed on such bytes resets the connection,
    /// and the client may lose a response that it has not read yet: the one that refuses its body, for instance.
    /// </summary>
    internal bool ClientStillSends { get; set; }

    /// <summary>The silence of a WebSocket, in seconds, after which its client is asked whether it is there, or then taken to be gone.</summary>
    internal int ForMessage { get; set; } = int.MaxValue;

    internal void Waits(For what) => _patience.Waits(what);

    private Taking _taking;
    private const int IsToBeCounted = 1, IsCounted = 2;
    private int _ofKernel; // one of these, or 0: the kernel's part is counted by who sends, or there is none

    /// <summary>The client is to take so many bytes of what it was sent, more or less, until <see cref="HasRoom"/>.</summary>
    /// <param name="bytes">How many.</param>
    /// <param name="isKernelCounted">Whether what the kernel holds of it is counted (<see cref="HeldShare.OfKernelWith"/>). If not, it is from the second on that it waits: it is for the client then, and not for its turn.</param>
    internal void WaitsForRoom(long bytes, bool isKernelCounted = true)
    {
        _taking.Begins(bytes);
        if (!isKernelCounted)
            Volatile.Write(ref _ofKernel, IsToBeCounted);
        Waits(For.Room);
    }

    /// <summary>It has taken them, or never will.</summary>
    internal void HasRoom()
    {
        Waits(For.Nothing);
        if (Volatile.Read(ref _ofKernel) != 0 && Interlocked.Exchange(ref _ofKernel, 0) == IsCounted)
            HeldBytes.Give(HeldShare.OfKernel);
    }

    /// <summary>By the timer, and whoever waited may go on meanwhile: what is counted is given back once, by the one that comes last.</summary>
    private void CountKernel()
    {
        if (!HeldBytes.TryTake(HeldShare.OfKernel))
            Cut(CutReasons.NoMemory);
        else if (Interlocked.CompareExchange(ref _ofKernel, IsCounted, IsToBeCounted) != IsToBeCounted)
            HeldBytes.Give(HeldShare.OfKernel);
    }

    /// <summary>The bytes that the client has taken since the connection began, whatever they are of. -1: nobody knows. Asked once a second while it is waited for, and not otherwise.</summary>
    private protected virtual long Taken => -1;

    /// <summary>The bytes that the client has sent since the connection began, whatever they are of. -1: nobody knows. Asked as <see cref="Taken"/> is.</summary>
    private protected virtual long Come => -1;

    private long _comeBefore; // that a body is waited for

    /// <summary>The rest of a body is waited for, that the kernel puts where it goes.</summary>
    internal void WaitsForFill()
    {
        _comeBefore = Come;
        Waits(For.Fill);
    }

    /// <summary>The body of another request is waited for.</summary>
    internal void BodyBegins() => _patience.BodyBegins();

    internal void Received(long bytes) => _patience.Received(bytes);

    private void End()
    {
        if (Ends is { } ends)
            ends();
        else
            _received!.CancelPendingRead();
    }

    /// <summary>Cuts the connection if its client is late. The host calls this once a second, from the time it made this until the connection ends.</summary>
    public void Look()
    {
        For what = _patience.What;
        int seconds = _patience.Pass();
        if (WaitsFor is { } asked)
        {
            For answer = asked();
            _answerSeconds = answer == _answer ? _answerSeconds + 1 : 1;
            _answer = answer;
            if (what == For.Nothing)
                (what, seconds) = (answer, _answerSeconds);
        }

        // Its read ends, and it sees why: it tells its client and ends. One that serves requests all the time is told of the stop too, once
        if (IsStopping && (what is For.Request or For.Message or For.RestOfMessage || (WaitsFor is not null && !_hasToldStop)))
        {
            _hasToldStop = true;
            End();
            return;
        }

        if (what == For.Room && seconds > 1 && Volatile.Read(ref _ofKernel) == IsToBeCounted)
            CountKernel();
        if (what == For.Message && seconds % ForMessage == 0)
            End(); // whoever reads asks the client, and waits again
        else if (what == For.Request && seconds > Limits.KeepAliveSeconds)
            End(); // nothing is under way: it ends as it does when the server stops
        else if (what == For.Room && _patience.What == For.Room ? _taking.IsLate(seconds, Taken) : what == For.Fill ? _patience.IsFillLate(Math.Max(Come - _comeBefore, 0)) : _patience.IsLate(what, seconds))
            Cut(CutReasons.TooSlow);
    }
}
