using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>
/// A connection of an endpoint: it takes the datagrams of its client, sends what the <see cref="QuicLink"/> has to say, when there is something or when it is time, and gives
/// the server what it serves.
/// </summary>
/// <remarks>
/// One thread at a time answers. That may be the one that receives, when nothing has to be computed for long; the thread pool does the rest, and all of the handshake, whose
/// keys and signature would make the other clients of the socket wait.
/// </remarks>
internal sealed class QuicConnection(QuicEndpoint endpoint, UdpSocket socket, SocketAddress client, ulong name) : ServerConnection(endpoint.Stopping), IThreadPoolWorkItem
{
    private const int MostWaiting = 64; // datagrams, during the handshake: a client has no more to say

    private QuicLink _link = null!;
    private Timer _timer = null!;

    // Until the handshake is over
    private readonly Queue<byte[]> _waiting = new();
    private volatile bool _isOpen;
    private int _isShaking = 1;

    // Who answers, and whether there is more to do since
    private int _isBusy, _isWanted;
    private long _ringsAt = long.MaxValue;
    private volatile bool _hasRung;
    private bool _hasFailed;

    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously); // the client has been told, or has told it
    private int _isForgotten, _isCut;

    /// <summary>Before anything else.</summary>
    public void Begin(QuicLink link)
    {
        _link = link;
        _timer = new Timer(static c => ((QuicConnection)c!).Ring(), this, Timeout.Infinite, Timeout.Infinite);
    }

    public bool IsOf(SocketAddress from) => client.Equals(from);

    // ---- What comes -------------------------------------------------------------------------------------------------------

    /// <summary>Takes a datagram. Gives whether <see cref="Answer"/> is to be called: if not, somebody else sees to it.</summary>
    public bool Take(Span<byte> datagram, long now)
    {
        if (!_isOpen)
        {
            lock (_waiting)
            {
                if (!_isOpen)
                {
                    if (_waiting.Count < MostWaiting)
                        _waiting.Enqueue(datagram.ToArray());
                    datagram = default;
                }
            }

            if (datagram.IsEmpty)
            {
                Schedule();
                return false;
            }
        }

        _link.Receive(datagram, now);
        return true;
    }

    private void TakeWaiting()
    {
        while (true)
        {
            byte[]? datagram;
            lock (_waiting)
            {
                if (!_waiting.TryDequeue(out datagram))
                {
                    _isOpen = _link.IsAgreed;
                    return;
                }
            }

            bool wasAgreed = _link.IsAgreed;
            _link.Receive(datagram, QuicEndpoint.Now);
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
        if (TryBegin())
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>The same, for the thread that has received: here and now, unless it is long.</summary>
    public void Answer()
    {
        if (TryBegin())
            _ = AnswerAsync(isReceiving: true);
    }

    private bool TryBegin()
    {
        Interlocked.Exchange(ref _isWanted, 1);
        return Interlocked.Exchange(ref _isBusy, 1) == 0;
    }

    void IThreadPoolWorkItem.Execute() => _ = AnswerAsync(isReceiving: false);

    private void Ring()
    {
        _hasRung = true;
        Schedule();
    }

    private async Task AnswerAsync(bool isReceiving)
    {
        while (true)
        {
            Interlocked.Exchange(ref _isWanted, 0);
            try
            {
                if (!_isOpen)
                    TakeWaiting();
                if (!await TrySendAsync(isReceiving).ConfigureAwait(false))
                {
                    ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false); // which goes on in the place of this
                    return;
                }
            }
            catch (Exception e)
            {
                endpoint.Tell(e);
                if (_hasFailed)
                    Forget(); // it cannot even be ended
                else
                    _ = _link.CloseAsync((long)Http3Error.InternalError);
                _hasFailed = true;
            }

            SetTimer();
            Volatile.Write(ref _isBusy, 0);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _isWanted) == 0 || Interlocked.Exchange(ref _isBusy, 1) == 1)
                return;
        }
    }

    /// <summary>Sends all that there is. False: there is more, and the thread that receives has others to look after.</summary>
    private async ValueTask<bool> TrySendAsync(bool isReceiving)
    {
        const int Datagram = QuicLink.LeastDatagram, Most = UdpSocket.MostTogether * Datagram;
        byte[] datagrams = ArrayPool<byte>.Shared.Rent(Most);
        try
        {
            while (true)
            {
                int length = 0, last;
                do
                {
                    last = _link.Write(datagrams.AsSpan(length, Datagram), QuicEndpoint.Now);
                    length += last;
                }
                while (last == Datagram && length < Most);
                if (length > 0)
                    await socket.SendAsync(datagrams.AsMemory(0, length), client).ConfigureAwait(false);
                if (last == 0)
                    return true;
                if (isReceiving && length == Most)
                    return false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(datagrams);
        }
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
        _timer.Change(Math.Clamp((at - QuicEndpoint.Now + 999) / 1000, 1, int.MaxValue), Timeout.Infinite);
    }

    /// <summary>Nothing more is to be known of it.</summary>
    public void Forget()
    {
        if (Interlocked.Exchange(ref _isForgotten, 1) != 0)
            return;
        EndHandshake();
        endpoint.Forget(name, this);
        _timer.Dispose();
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
            endpoint.Release();
        }
    }

    public override void Refuse() => _ = EndAsync(Http3Error.ExcessiveLoad);

    protected internal override void Abort(string reason)
    {
        if (Interlocked.Exchange(ref _isCut, 1) != 0)
            _over.TrySetResult(); // it was told before, and nothing leaves
        _ = _link.CloseAsync((long)Http3Error.InternalError);
    }
}
