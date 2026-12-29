using System.Buffers;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http2;

/// <summary>A request of HTTP/2 and its response. Everything here is done by whoever holds the connection (<see cref="Http2Connection.Enter"/>).</summary>
internal sealed class Http2Stream(Http2Connection connection) : StreamExchange
{
    private const int MostWaiting = 64 * 1024; // of what is written before its writer waits

    public int Id;
    public long SendWindow;
    public long ReceiveWindow;
    public int Credit;             // received and read, not told to the client yet
    public int Uncredited;         // received, and not read
    public bool IsAborted, IsQueued, IsKept, IsServed;

    // The request
    private long _bodyReceived;
    private PooledBuffer _receiving = new(), _reading = new();
    private bool _wantsWhole;
    private int _most;
    private readonly Signal _readable = new(), _writable = new();

    // The response
    private bool _started, _ended;
    private long _toWrite;
    private PooledBuffer? _fields, _trailers;
    private readonly PooledBuffer _rest = new(); // written, and not sent yet
    private ReadOnlyMemory<byte> _lent;          // the same, from memory that stays as it is. Before the rest

    public override bool HasStarted => _started;

    public override long? ContentLength => Length >= 0 ? Length : RemoteEnded && _bodyReceived == 0 ? 0 : null;

    /// <summary>Whether all that the response is made of has left: the stream is over.</summary>
    public bool IsSent => _ended && Waiting == 0;

    /// <summary>Whether more of its body came than is read for nothing.</summary>
    public bool IsBodyLarge => _bodyReceived > 256 * 1024;

    /// <summary>For the rest of its body, or for room to send what is written. A WebSocket may say nothing for as long as it likes.</summary>
    public bool WaitsForClient => (_readable.IsAwaited && !IsSocket) || Waiting > 0;

    /// <summary>The seconds since all of its response left, while its client has not ended its side.</summary>
    public int Lingered;

    public long Waiting => _lent.Length + _rest.Length;

    public void Begin(int id, long sendWindow, int receiveWindow, bool isEnded)
    {
        Id = id;
        SendWindow = sendWindow;
        ReceiveWindow = receiveWindow;
        Credit = Uncredited = 0;
        IsAborted = IsQueued = IsKept = IsServed = false;
        BeginHead(isEnded);
        _wantsWhole = _hasTold = false;
        Lingered = 0;
        _bodyReceived = 0;
        _started = _ended = false;
        _toWrite = -1;
    }

    public void Release()
    {
        ReleaseHead();
        _receiving.Release();
        _reading.Release();
        GiveUpRest();
        _fields?.Release();
        _trailers?.Release();
        _lent = default;
    }

    // ---- The body of the request ----------------------------------------------------------------------------

    /// <summary>Bytes of the body, or its end. False: they are not those that were told. Whoever waits goes on, and the stream may be over after this.</summary>
    public bool Receive(ReadOnlySpan<byte> data, bool isLast)
    {
        _bodyReceived += data.Length;
        if (Length >= 0 && (_bodyReceived > Length || (isLast && _bodyReceived != Length)))
            return false;
        if (IsServed)
        {
            connection.Read(this, data.Length); // nobody reads it any more
            RemoteEnded |= isLast;
            return true;
        }

        if (!data.IsEmpty)
        {
            _receiving.Write(data);
            if (_wantsWhole)
                connection.Read(this, data.Length); // the client is not to wait for the end before it sends it
        }

        RemoteEnded |= isLast;
        if (isLast || !_wantsWhole || _receiving.Length > _most)
            _readable.Set();
        return true;
    }

    public override ValueTask<ReadOnlySequence<byte>> ReadWholeAsync(int most)
    {
        if (Length > most)
            RequestException.Throw(413, "The body is too large.");
        if (RemoteEnded && _receiving.Length == 0)
            return default;
        return ReadWhole(most);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlySequence<byte>> ReadWhole(int most)
    {
        ValueTask waiting = default;
        bool taken = connection.Enter();
        try
        {
            _wantsWhole = true;
            _most = most;
            connection.Read(this, Uncredited);
            if (!RemoteEnded && _receiving.Length <= most)
                waiting = WaitForBody();
        }
        finally
        {
            connection.Exit(taken);
        }

        await waiting.ConfigureAwait(false);
        if (_receiving.Length > most)
            RequestException.Throw(413, "The body is too large.");
        return new ReadOnlySequence<byte>(_receiving.WrittenMemory);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ReadOnlySequence<byte>> ReadAsync()
    {
        while (true)
        {
            ValueTask waiting;
            bool taken = connection.Enter();
            try
            {
                _reading.Clear();
                (_reading, _receiving) = (_receiving, _reading);
                if (_reading.Length > 0)
                {
                    connection.Read(this, _reading.Length);
                    return new ReadOnlySequence<byte>(_reading.WrittenMemory);
                }

                if (RemoteEnded || IsToldToStop)
                    return default;
                waiting = WaitForBody();
            }
            finally
            {
                connection.Exit(taken);
            }

            await waiting.ConfigureAwait(false);
        }
    }

    private protected override void WakeReader() => _readable.Set();

    private protected override Exception TooMuch() => new Http2Exception(Http2Error.EnhanceYourCalm, "The headers are too large.");

    private bool _hasTold;

    /// <summary>The body is waited for: a client that asked whether to send it is told to (RFC 9110, 10.1.1).</summary>
    private ValueTask WaitForBody()
    {
        ValueTask waiting = Wait(_readable);
        if (!_hasTold && !_started && AsksWhetherToSend)
            connection.WriteContinue(Id);
        _hasTold = true;
        return waiting;
    }

    private ValueTask Wait(Signal signal) => IsAborted ? throw Aborted() : signal.Wait();

    private static IOException Aborted() => new("The stream was reset.");

    /// <summary>The stream is over before its response: whoever waits for it learns it.</summary>
    public void Abort()
    {
        IsAborted = true;
        _lent = default;
        GiveUpRest();
        _readable.Set(Aborted());
        _writable.Set(Aborted());
    }

    // ---- The response ---------------------------------------------------------------------------------------

    private protected override void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        PooledBuffer fields = _fields ??= new PooledBuffer();
        fields.Advance(HpackEncoder.WriteField(fields.GetSpan(name.Length + value.Length + 16), name, value));
    }

    private protected override void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        PooledBuffer trailers = _trailers ??= new PooledBuffer();
        trailers.Advance(HpackEncoder.WriteField(trailers.GetSpan(name.Length + value.Length + 16), name, value));
    }

    /// <summary>What goes behind the body, coded; empty, its last frame ends the stream.</summary>
    public ReadOnlySpan<byte> Trailers => _trailers is null ? default : _trailers.Written;

    /// <summary>What is written here leaves at once, as far as the client takes it.</summary>
    public override ValueTask FlushAsync() => default;

    private void WriteHead(ReadOnlySpan<byte> contentType, long length, bool isLast)
    {
        connection.WriteHeaders(Id, StatusToTell, contentType, Status is 204 or 304 ? -1 : length, _fields is null ? default : _fields.Written, isLast);
        _fields?.Release();
        _started = true;
        _ended = isLast;
    }

    public override void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
                return;
            Check(contentType, !body.IsEmpty, _started);
            bool hasBody = !body.IsEmpty && Verb != Verb.Head;
            WriteHead(contentType, body.Length, !hasBody);
            if (!hasBody)
                return;
            _ended = true;
            if (connection.TryWriteWhole(this, body))
                return;
            Keep(body.Length);
            _rest.Write(body);
            connection.Queue(this);
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    public override void RespondWith(ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body)
    {
        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
                return;
            Check(contentType, !body.IsEmpty, _started);
            bool hasBody = !body.IsEmpty && Verb != Verb.Head;
            WriteHead(contentType, body.Length, !hasBody);
            if (!hasBody)
                return;
            _ended = true;
            if (connection.TryWriteWhole(this, body.Span))
                return;
            _lent = body;
            connection.Queue(this);
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    public override void Start(ReadOnlySpan<byte> contentType, long length)
    {
        Check(contentType, hasBody: false, _started);
        if (HasNoBody)
            length = 0;
        bool taken = connection.Enter();
        try
        {
            if (!IsAborted)
                WriteHead(contentType, length, isLast: false);
            _started = true;
            _toWrite = length;
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    public override ValueTask WriteAsync(ReadOnlySequence<byte> piece)
    {
        CheckPiece(_started && !_ended);
        if (piece.IsEmpty || Verb == Verb.Head)
            return default;
        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
                throw Aborted();
            if (_toWrite >= 0 && (_toWrite -= piece.Length) < 0)
                throw new InvalidOperationException("The response is longer than was told.");
            Keep(piece.Length);
            _rest.Write(piece);
            connection.Queue(this);
            return _rest.Length < MostWaiting ? default : Wait(_writable);
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    /// <summary>The handler is done.</summary>
    public void End(Exception? error)
    {
        if (IsAborted)
            return;
        if (!_started)
        {
            Status = error switch
            {
                null => 404,
                RequestException e => e.Status,
                _ => 500,
            };
            _fields?.Release();
            Respond(default, default(ReadOnlySpan<byte>));
        }
        else if (error is not null || (_toWrite > 0 && Verb != Verb.Head))
        {
            connection.Reset(this, Http2Error.InternalError); // it is not whole, and the client has to see that
        }
        else if (!_ended)
        {
            _ended = true;
            if (Waiting == 0)
                connection.WriteEnd(this, default);
        }
    }

    /// <summary>So many bytes more, or fewer, wait in <see cref="_rest"/>: the connection counts those of all its streams.</summary>
    private void Keep(long bytes) => connection.Holds(bytes);

    private void GiveUpRest()
    {
        Keep(-_rest.Length);
        _rest.Release();
    }

    /// <summary>What is to leave next, <paramref name="most"/> bytes of it at most.</summary>
    public ReadOnlySpan<byte> Next(int most, out bool isLast)
    {
        ReadOnlySpan<byte> next = _lent.IsEmpty ? _rest.Written : _lent.Span;
        next = next[..Math.Min(most, next.Length)];
        isLast = _ended && next.Length == Waiting;
        return next;
    }

    public void Sent(int count)
    {
        if (_lent.IsEmpty)
        {
            _rest.Consume(count);
            Keep(-count);
        }
        else
        {
            _lent = _lent[count..];
        }
    }

    /// <summary>The writer that waited for room goes on.</summary>
    public void TellRoom()
    {
        if (_writable.IsAwaited && _rest.Length < MostWaiting / 2)
            _writable.Set();
    }
}
