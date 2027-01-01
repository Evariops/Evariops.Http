using System.Diagnostics.CodeAnalysis;
using System.Net;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;
using Evariops.Http.Tls;
using Evariops.IO.Rings;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Quic;

/// <summary>
/// A connection of an endpoint: it takes the datagrams of its client, sends what the <see cref="QuicLink"/> has to say, when there is something or when it is time, and gives
/// the server what it serves.
/// </summary>
/// <remarks>
/// Whoever does something with it is in its lane, and answers as he leaves (<see cref="Leaves"/>), when that does not take long. The thread pool does the rest, and all of the handshake, whose keys and signature would make the
/// other clients of the port wait. When a ring receives, it serves the requests too, unless handlers may block: those that came together are answered together.
/// </remarks>
internal sealed class QuicConnection(QuicEndpoint endpoint, UdpPort port, UdpPeer client, ulong name, bool isServedByRing) : ServerConnection(endpoint.Stopping), IThreadPoolWorkItem
{
    private const int MostWaiting = 64;  // datagrams, during the handshake: a client has no more to say
    private const int MostLeft = 256;    // that come while somebody else is in the lane
    private const int MostSendsHere = 2; // by who has others to look after

    private QuicLink _link = null!;
    private volatile UdpPeer _client = client; // where it was lately: the link knows better
    private Timer _timer = null!;
    private RingAlarm? _alarm; // of the ring, which wakes no other thread for it

    // Until the handshake is over
    private readonly Mailbox<(byte[] Datagram, Mark Mark)> _waiting = new(MostWaiting);
    private volatile bool _isOpen;
    private int _isShaking = 1;

    // What is to be done before the lane is left
    private bool _mustAnswer, _isTakingIn, _isToServe;
    private bool _hasRung, _hasFailed, _hasTold;
    private long _ringsAt = long.MaxValue;

    private int _isScheduled; // the thread pool is to answer
    private int _left;

    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously); // the client has been told, or has told it
    private int _isForgotten, _isCut;

    /// <summary>Where its client is now: it may go elsewhere.</summary>
    protected override IPEndPoint? Peer => _client.Path.RemoteAddress;

    private const long Unknown = long.MaxValue;
    private long _cameBefore = Unknown; // all that it was given

    internal override long CameBefore => Volatile.Read(ref _cameBefore);

    internal override bool IsServedByRing => isServedByRing;

    internal override bool IsHere => !isServedByRing || _servedBy == Environment.CurrentManagedThreadId;

    private readonly Signal _isBack = new(goesOnElsewhere: true);

    internal override ValueTask ComeBackAsync()
    {
        ValueTask isBack = _isBack.Wait();
        Lane.Do(static c => c._link.Raise(c._isBack), this);
        return isBack;
    }

    /// <summary>That of the link which it carries.</summary>
    public Lane Lane => field ??= new Lane(Leaves, endpoint.Tell);

    /// <summary>In the lane: there is something to send, which leaves when whoever is there does.</summary>
    public void HasToSend() => _mustAnswer = true;

    /// <summary>Before anything else.</summary>
    public void Begin(QuicLink link)
    {
        _link = link;
        _link.HoldsBack = isServedByRing;
        _timer = new Timer(static c => ((QuicConnection)c!).RingElsewhere(), this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>What routers have said of what comes.</summary>
    public MarksTold Marked => _link.Marked;

    // ---- What comes -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a datagram, wherever its client is now. It comes by another port of the endpoint when that is elsewhere than before, but any of them may send there. Gives whether
    /// <see cref="Answer"/> is to be called: if not, somebody else sees to it.
    /// </summary>
    public bool Take(UdpPort by, Span<byte> datagram, in RingDatagramPath from, Mark mark, long now)
    {
        SeeWhenItCame(by.CameBefore);
        if (!_isOpen)
        {
            if (!_client.Path.HasSameRemote(from))
                return false; // nobody goes elsewhere before the handshake is over
            _waiting.Put((datagram.ToArray(), mark)); // a few small ones, that wait for long: each would have the memory of many
            Schedule(); // it may be open since: what waits is looked for all the same
            return false;
        }

        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                Take(datagram, from, mark, now);
            return true;
        }

        if (Interlocked.Increment(ref _left) > MostLeft || by.Keep(datagram, out Memory<byte> there) is not { } kept)
        {
            Interlocked.Decrement(ref _left); // it is lost, as it might have been on its way
            return true;
        }

        RingDatagramPath where = from;
        Lane.Do(c =>
        {
            Interlocked.Decrement(ref c._left);
            try
            {
                c.Take(there.Span, where, mark, now);
            }
            finally
            {
                kept.Release();
            }
        }, this);
        return true;
    }

    /// <summary>In the lane. What it brings about is done once all that came with it is there.</summary>
    private void Take(Span<byte> datagram, in RingDatagramPath from, Mark mark, long now)
    {
        UdpPeer client = _client;
        bool isThere = client.Path.HasSameRemote(from);
        _link.Receive(datagram, now, isThere ? client : new UdpPeer(from), mark);
        if (!isThere)
            _client = (UdpPeer)_link.Path!;
        _isTakingIn = true;
    }

    /// <summary>It never goes back: the ports of an endpoint are of several threads, and one that is late may have a datagram of this client too, when it has moved.</summary>
    private void SeeWhenItCame(long cameBefore)
    {
        long known = Volatile.Read(ref _cameBefore);
        while (known < cameBefore || known == Unknown)
        {
            long now = Interlocked.CompareExchange(ref _cameBefore, cameBefore, known);
            if (now == known)
                return;
            known = now;
        }
    }

    /// <summary>On a thread that may take its time: the handshake is in there.</summary>
    private void TakeWaiting()
    {
        foreach ((byte[] datagram, Mark mark) in _waiting.TakeAll())
        {
            bool wasAgreed = _link.IsAgreed;
            _link.Receive(datagram, QuicEndpoint.Now, mark: mark);
            if (_link.Refusal is { } refusal && !_hasTold)
            {
                _hasTold = true;
                endpoint.Tell(refusal, Client);
            }

            if (wasAgreed || !_link.IsAgreed)
                continue;
            EndHandshake();
            endpoint.Accept(this);
        }

        _isOpen = _link.IsAgreed;
    }

    /// <summary>It is over, for better or worse: another may take its place.</summary>
    private void EndHandshake()
    {
        if (Interlocked.Exchange(ref _isShaking, 0) != 0)
            endpoint.EndHandshake();
    }

    // ---- What leaves --------------------------------------------------------------------------------------------------------

    /// <summary>Whoever entered the lane is about to leave it, and what he did, or others had left, may have brought about something to send, or that somebody goes on.</summary>
    /// <param name="again">Whether he was about to before: others have something to do all the time, and he is not to stay for that.</param>
    private void Leaves(bool again)
    {
        if (_isTakingIn)
            return; // more may come: Answer follows
        if (_link.HasHeldBack)
        {
            if (!_isToServe)
            {
                _isToServe = true;
                port.Serve(static c => ((QuicConnection)c!).ServeAndAnswer(), this); // for all that came together to have one answer
            }
        }
        else if (!_mustAnswer || Volatile.Read(ref _isScheduled) != 0)
        {
            // There is nothing to do, or somebody else is about to
        }
        else if (again || !_isOpen)
        {
            Schedule();
        }
        else
        {
            AnswerHere(mayTakeLong: false);
        }
    }

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _isScheduled, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        Interlocked.Exchange(ref _isScheduled, 0);
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                AnswerHere(mayTakeLong: true);
        }
        else
        {
            Lane.Do(static c => c._mustAnswer = true, this);
        }
    }

    private volatile int _servedBy; // the thread that serves what came, while it does

    /// <summary>The thread that receives has nothing more for now.</summary>
    public void Answer() => Lane.Do(static c => (c._isTakingIn, c._mustAnswer) = (false, true), this);

    /// <summary>Has those go on who waited for what came. A ring does that in the lane: all that it has waits for the handlers that it serves, whoever is there. When it has others do so, the connection goes on meanwhile.</summary>
    private void ServeAndAnswer()
    {
        if (!Lane.TryEnter(out Lane.Turn turn))
        {
            Lane.Do(static c => c._isToServe = false, this); // whoever is there has this called again
            return;
        }

        using (turn)
        {
            _isToServe = false;
            if (port.IsHere)
            {
                (int servedBy, _servedBy) = (_servedBy, Environment.CurrentManagedThreadId); // it may be called within a handler that waits
                using (Lane.LetHandlersIn())
                {
                    while (_link.TryGetHeldBack(out Signal? next))
                    {
                        next.GoOn(here: true);
                        Lane.DoLeft(); // what others have left for those that are served here is before what the next ones do
                    }
                }

                _servedBy = servedBy;
                _mustAnswer = true;
                return;
            }
        }

        while (TryGetHeldBack(out Signal? next))
        {
            _servedBy = Environment.CurrentManagedThreadId;
            next.GoOn(here: true);
        }

        _servedBy = 0;
        Lane.Do(static c => c._mustAnswer = true, this);
    }

    /// <summary>The next one, for a thread that is not in the lane. None, when somebody else is there, who sees to it that they go on.</summary>
    private bool TryGetHeldBack([NotNullWhen(true)] out Signal? next)
    {
        next = null;
        if (!Lane.TryEnter(out Lane.Turn turn))
            return false;
        using (turn)
        {
            return _link.TryGetHeldBack(out next);
        }
    }

    /// <summary>It is time, says the alarm of a ring.</summary>
    private void Ring() => Lane.Do(static c => (c._hasRung, c._mustAnswer) = (true, true), this);

    /// <summary>Or the timer of a thread that has no alarm. Where there is a ring, that one answers, and sets its own for the next time.</summary>
    private void RingElsewhere()
    {
        if (port.IsRing)
            port.Serve(static c => ((QuicConnection)c!).Ring(), this);
        else
            Ring();
    }

    /// <summary>In the lane. Sends what there is, and sees when there will be more.</summary>
    /// <param name="mayTakeLong">Whether that may be much, for a thread that has nothing else to do. Otherwise, such a one goes on with the rest.</param>
    private void AnswerHere(bool mayTakeLong)
    {
        _mustAnswer = false;
        try
        {
            if (mayTakeLong && !_waiting.IsEmpty)
                TakeWaiting();
            for (int sends = 1; !SendNext(_link, port, _client, QuicEndpoint.Now, out int length); sends++)
            {
                if (mayTakeLong)
                {
                    Lane.DoLeft(); // the client has something to say meanwhile, and may take more then
                }
                else if (sends >= MostSendsHere || length == UdpRoom.Length)
                {
                    _mustAnswer = true;
                    Schedule();
                    return;
                }
            }

            SetTimer();
        }
        catch (Exception e)
        {
            endpoint.Tell(e);
            if (_hasFailed)
                Forget(); // it cannot even be ended
            else
                _link.Close((long)Http3Error.InternalError); // which is to leave too
            _hasFailed = true;
        }
    }

    /// <summary>Sends the next datagrams, as many as may leave together, for they go to the same place and say the same. Gives whether there is nothing behind them.</summary>
    internal static bool SendNext(QuicLink link, UdpPort port, UdpPeer client, long now, out int length)
    {
        length = 0;
        UdpRoom room = UdpRoom.Take(); // if what follows fails, nobody has it any more
        Span<byte> bytes = room.Memory.Span;
        (UdpPeer to, Mark mark) = (client, Mark.None);
        int size = link.DatagramSize, last;
        do
        {
            last = link.Write(length == 0 ? bytes : bytes.Slice(length, size), now, out IPath? there, out Mark says);
            if (length > 0 && last > 0 && (there != to || says != mark))
            {
                UdpRoom other = UdpRoom.Take(); // it goes elsewhere than those before it, or says something else to routers: that is seldom
                bytes.Slice(length, last).CopyTo(other.Memory.Span);
                port.Send(room, length, size, to, mark);
                port.Send(other, last, size, (UdpPeer)there!, says);
                return false;
            }

            if (last > 0)
                (to, mark) = ((UdpPeer)there!, says);
            length += last;
        }
        while (last == size && length + size <= UdpRoom.Length);
        if (length > 0)
            port.Send(room, length, Math.Max(size, last), to, mark); // the first may be larger than those before it, and goes alone then
        else
            room.Dispose();
        return last == 0;
    }

    /// <summary>
    /// For the next time that there is something to do though nothing happens. The ring has one alarm for each connection, and puts it off for next to nothing. Any other thread lets what is set ring too early: most of what
    /// it is for is over by then.
    /// </summary>
    private void SetTimer()
    {
        if (_link.IsOver)
        {
            EndHandshake();
            _over.TrySetResult();
        }

        if (_link.IsGone)
        {
            Forget();
            return;
        }

        if (_hasRung)
            (_hasRung, _ringsAt) = (false, long.MaxValue);
        long at = _link.LookAt;
        if (at == _ringsAt)
            return;
        long after = Math.Clamp(at - QuicEndpoint.Now, 1000, int.MaxValue * 1000L);
        RingAlarm? before = Volatile.Read(ref _alarm), alarm = port.TrySetAlarm(TimeSpan.FromMicroseconds(after), static c => ((QuicConnection)c!).Ring(), this, before);
        if (alarm is not null)
        {
            if (alarm != before)
                Interlocked.Exchange(ref _alarm, alarm)?.Cancel();
        }
        else if (at < _ringsAt)
        {
            _timer.Change((after + 999) / 1000, Timeout.Infinite); // and that of the ring is let ring, if there is one: cancelled from here, it would stay in the ring until its time, with each that follows it
        }
        else
        {
            return;
        }

        _ringsAt = at;
    }

    /// <summary>Nothing more is to be known of it. Any thread.</summary>
    public void Forget()
    {
        if (Interlocked.Exchange(ref _isForgotten, 1) != 0)
            return;
        EndHandshake();
        endpoint.Forget(name, this);
        _timer.Dispose();
        Interlocked.Exchange(ref _alarm, null)?.Cancel(); // else it would keep this until then
        Lane.Do(static l => l.Dispose(), _link);
        _over.TrySetResult();
    }

    // ---- For the server ------------------------------------------------------------------------------------------------------

    public override Task ServeAsync(Router router, TlsOffer? tls, bool isHttp2) => new Http3Connection(_link, router, this).RunAsync();

    /// <summary>Over once the client is told, or has told it. It is known for some time after, for a client that has not heard.</summary>
    public override async Task EndAsync()
    {
        Enter(Phase.Ending);
        await EndAsync(Http3Error.None).ConfigureAwait(false);
    }

    private async Task EndAsync(Http3Error error)
    {
        try
        {
            _link.Close((long)error); // if it was not over already
            await _over.Task.ConfigureAwait(false);
        }
        finally
        {
            await endpoint.ReleaseAsync().ConfigureAwait(false);
        }
    }

    protected override ValueTask DropAsync() => new(EndAsync(Http3Error.ExcessiveLoad));

    protected internal override void Abort(string reason)
    {
        if (Interlocked.Exchange(ref _isCut, 1) != 0)
            _over.TrySetResult(); // it was told before, and nothing leaves
        _link.Close((long)Http3Error.InternalError);
    }
}
