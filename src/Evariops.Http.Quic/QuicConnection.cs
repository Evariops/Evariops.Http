using System.Net;
using System.Security.Cryptography;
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
/// One thread at a time answers. That may be the one that receives, when nothing has to be computed for long; the thread pool does the rest, and all of the handshake, whose
/// keys and signature would make the other clients of the port wait. When it is a ring's, it serves the requests too, unless handlers may block: those that came together are answered together.
/// </remarks>
internal sealed class QuicConnection(QuicEndpoint endpoint, UdpPort port, UdpPeer client, ulong name, bool isServedByRing) : ServerConnection(endpoint.Stopping), IThreadPoolWorkItem
{
    private const int MostWaiting = 64; // datagrams, during the handshake: a client has no more to say
    private const int MostSendsHere = 2;

    private QuicLink _link = null!;
    private volatile UdpPeer _client = client; // where it was lately: the link knows better
    private Timer _timer = null!;
    private RingAlarm? _alarm; // of the ring, which wakes no other thread for it

    // Until the handshake is over
    private readonly Queue<(byte[] Datagram, Mark Mark)> _waiting = new();
    private volatile bool _isOpen;
    private int _isShaking = 1;

    // Who answers, and whether there is more to do since
    private int _isBusy, _isWanted;
    private int _sendsHere; // calls, by the thread that receives since it began to answer
    private long _ringsAt = long.MaxValue;
    private volatile bool _hasRung;
    private bool _hasFailed, _hasTold;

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
        ValueTask isBack = _link.HoldBack(_isBack);
        port.Serve(static c => ((QuicConnection)c!).ServeAndAnswer(), this);
        return isBack;
    }

    /// <summary>Before anything else.</summary>
    public void Begin(QuicLink link)
    {
        _link = link;
        _timer = new Timer(static c => ((QuicConnection)c!).RingElsewhere(), this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>What routers have said of what comes.</summary>
    public MarksTold Marked => _link.Marked;

    // ---- What comes -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a datagram, wherever its client is now. It comes by another port of the endpoint when that is elsewhere than before, but any of them may send there. Gives whether
    /// <see cref="Answer"/> is to be called: if not, somebody else sees to it.
    /// </summary>
    public bool Take(Span<byte> datagram, in RingDatagramPath from, Mark mark, long now, long cameBefore)
    {
        SeeWhenItCame(cameBefore);
        UdpPeer client = _client;
        bool isHere = client.Path.HasSameRemote(from);
        if (!_isOpen)
        {
            if (!isHere)
                return false; // nobody goes elsewhere before the handshake is over
            lock (_waiting)
            {
                if (!_isOpen)
                {
                    if (_waiting.Count < MostWaiting)
                        _waiting.Enqueue((datagram.ToArray(), mark));
                    datagram = default;
                }
            }

            if (datagram.IsEmpty)
            {
                Schedule();
                return false;
            }
        }

        try
        {
            _link.Receive(datagram, now, isHere ? client : new UdpPeer(from), mark, holdsBack: isServedByRing);
        }
        catch
        {
            _link.GoOn(here: false); // nobody is to answer
            throw;
        }

        if (!isHere)
            _client = (UdpPeer)_link.Path!;
        return true;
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

    private void TakeWaiting()
    {
        while (true)
        {
            (byte[] Datagram, Mark Mark) next;
            lock (_waiting)
            {
                if (!_waiting.TryDequeue(out next))
                {
                    _isOpen = _link.IsAgreed;
                    return;
                }
            }

            bool wasAgreed = _link.IsAgreed;
            _link.Receive(next.Datagram, QuicEndpoint.Now, mark: next.Mark);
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
    }

    /// <summary>It is over, for better or worse: another may take its place.</summary>
    private void EndHandshake()
    {
        if (Interlocked.Exchange(ref _isShaking, 0) != 0)
            endpoint.EndHandshake();
    }

    // ---- What leaves --------------------------------------------------------------------------------------------------------

    /// <summary>There is something to send, or may be: the thread pool sees to it. What is written meanwhile goes with it.</summary>
    public void Schedule()
    {
        if (_servedBy != 0 && _servedBy == Environment.CurrentManagedThreadId)
            return; // which answers once it is done
        if (TryBegin())
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    private volatile int _servedBy; // the thread that serves what came, while it does

    /// <summary>The same, for the thread that has received: here and now, unless it is long. A ring has what came served before that, for all of it to have one answer.</summary>
    public void Answer()
    {
        if (isServedByRing && _link.HoldsBack)
        {
            port.Serve(static c => ((QuicConnection)c!).ServeAndAnswer(), this);
            return;
        }

        if (!TryBegin())
            return;
        _sendsHere = 0;
        AnswerNow(isReceiving: true);
    }

    private void ServeAndAnswer()
    {
        _servedBy = Environment.CurrentManagedThreadId;
        _link.GoOn();
        _servedBy = 0;
        if (!TryBegin())
            return;
        _sendsHere = 0;
        AnswerNow(isReceiving: true);
    }

    private bool TryBegin()
    {
        Interlocked.Exchange(ref _isWanted, 1);
        return Interlocked.Exchange(ref _isBusy, 1) == 0;
    }

    void IThreadPoolWorkItem.Execute() => AnswerNow(isReceiving: false);

    /// <summary>It is time, says the alarm of a ring.</summary>
    private void Ring()
    {
        _hasRung = true;
        Answer();
    }

    /// <summary>Or the timer of a thread that has no alarm. Where there is a ring, that one answers, and sets its own for the next time.</summary>
    private void RingElsewhere()
    {
        if (port.IsRing)
        {
            port.Serve(static c => ((QuicConnection)c!).Ring(), this);
            return;
        }

        _hasRung = true;
        Schedule();
    }

    private void AnswerNow(bool isReceiving)
    {
        while (true)
        {
            Interlocked.Exchange(ref _isWanted, 0);
            try
            {
                if (!_isOpen)
                    TakeWaiting();
                if (!TrySend(isReceiving))
                {
                    ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false); // which goes on in the place of this
                    return;
                }

                SetTimer();
            }
            catch (Exception e)
            {
                endpoint.Tell(e);
                if (_hasFailed)
                    Forget(); // it cannot even be ended
                else
                    _ = _link.CloseAsync((long)Http3Error.InternalError); // which has this go round once more, for that to leave
                _hasFailed = true;
            }

            Volatile.Write(ref _isBusy, 0);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _isWanted) == 0 || Interlocked.Exchange(ref _isBusy, 1) == 1)
                return;
        }
    }

    /// <summary>Sends all that there is. False: there is more, and the thread that receives has others to look after.</summary>
    private bool TrySend(bool isReceiving)
    {
        bool isAll;
        do
        {
            isAll = SendNext(_link, port, _client, QuicEndpoint.Now, out int length);
            if (isReceiving && !isAll && (++_sendsHere >= MostSendsHere || length == UdpRoom.Length))
                break;
        }
        while (!isAll);

        return isAll;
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

    /// <summary>For the next time that there is something to do though nothing happens. A timer that rings too early is let to: most of what it is for is over by then.</summary>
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
        if (at >= _ringsAt)
            return;
        _ringsAt = at;
        long after = Math.Clamp(at - QuicEndpoint.Now, 1000, int.MaxValue * 1000L);
        RingAlarm? alarm = port.TrySetAlarm(TimeSpan.FromMicroseconds(after), static c => ((QuicConnection)c!).Ring(), this);
        if (alarm is not null)
            Interlocked.Exchange(ref _alarm, alarm)?.Cancel();
        else
            _timer.Change((after + 999) / 1000, Timeout.Infinite); // and that of the ring is let ring, if there is one: cancelled from here, it would stay in the ring until its time, with each that follows it
    }

    /// <summary>Nothing more is to be known of it.</summary>
    public void Forget()
    {
        if (Interlocked.Exchange(ref _isForgotten, 1) != 0)
            return;
        EndHandshake();
        endpoint.Forget(name, this);
        _timer.Dispose();
        Interlocked.Exchange(ref _alarm, null)?.Cancel(); // else it would keep this until then
        _link.Dispose();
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
            await _link.CloseAsync((long)error).ConfigureAwait(false); // if it was not over already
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
        _ = _link.CloseAsync((long)Http3Error.InternalError);
    }
}
