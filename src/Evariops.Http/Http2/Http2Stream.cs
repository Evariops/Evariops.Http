using System.Buffers;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Http2;

/// <summary>A request of HTTP/2 and its response. Everything here is done by whoever holds the connection (<see cref="Http2Connection.Enter"/>).</summary>
internal sealed class Http2Stream(Http2Connection connection) : Exchange, IFieldSink
{
    [Flags]
    private enum Seen : byte
    {
        Method = 1,
        Path = 2,
        Scheme = 4,
        Authority = 8,
        Regular = 16,
        Protocol = 32,
    }

    private const int MostWaiting = 64 * 1024; // of what is written before its writer waits

    public int Id;
    public long SendWindow;
    public long ReceiveWindow;
    public int Credit;             // received and read, not told to the client yet
    public int Uncredited;         // received, and not read
    public bool RemoteEnded, IsAborted, IsQueued, IsKept, IsServed;

    // The request
    private Seen _seen;
    private bool _malformed, _isTrailer;
    private bool _asksForSocket;   // an extended CONNECT (RFC 8441)
    private Http2Pipe? _socket;    // that was accepted
    private int _listSize, _path, _pathSize, _cookies;
    private long _length;          // of the body, -1: not told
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

    public override long? ContentLength => _length >= 0 ? _length : RemoteEnded && _bodyReceived == 0 ? 0 : null;

    public bool TooLarge { get; private set; }

    /// <summary>Whether all that the response is made of has left: the stream is over.</summary>
    public bool IsSent => _ended && Waiting == 0;

    /// <summary>Whether more of its body came than is read for nothing.</summary>
    public bool IsBodyLarge => _bodyReceived > 256 * 1024;

    /// <summary>For the rest of its body, or for room to send what is written. A WebSocket may say nothing for as long as it likes.</summary>
    public bool WaitsForClient => (_readable.IsAwaited && _socket is null) || Waiting > 0;

    /// <summary>The seconds since all of its response left, while its client has not ended its side.</summary>
    public int Lingered;

    public long Waiting => _lent.Length + _rest.Length;

    public void Begin(int id, long sendWindow, int receiveWindow, bool isEnded)
    {
        Id = id;
        SendWindow = sendWindow;
        ReceiveWindow = receiveWindow;
        RemoteEnded = isEnded;
        Credit = Uncredited = 0;
        IsAborted = IsQueued = IsKept = IsServed = false;
        Head = Head.Rent();
        ResetRequest();
        Verb = Verb.Other;
        _seen = 0;
        _malformed = _isTrailer = TooLarge = _wantsWhole = _asksForSocket = IsToldToStop = false;
        Lingered = 0;
        _listSize = _cookies = 0;
        _length = -1;
        _bodyReceived = 0;
        _started = _ended = false;
        _toWrite = -1;
    }

    public void Release()
    {
        Head?.Return();
        Head = null!;
        _receiving.Release();
        _reading.Release();
        GiveUpRest();
        _fields?.Release();
        _trailers?.Release();
        _socket?.Release();
        _socket = null;
        _lent = default;
    }

    // ---- The head of the request ----------------------------------------------------------------------------

    Head IFieldSink.Head => Head;

    public void ExpectTrailers()
    {
        _isTrailer = true;
        _listSize = 0;
    }

    public bool Counts(int length)
    {
        if ((_listSize += length + 32) <= Head.MostBytes)
            return true;
        TooLarge = true;
        return _listSize <= Head.MostBytes * 4 ? false : throw new Http2Exception(Http2Error.EnhanceYourCalm, "The headers are too large.");
    }

    public void Add(FieldKind kind, int name, int nameLength, int value, int valueLength, bool isValueValid)
    {
        if (!isValueValid || (_isTrailer && kind is > FieldKind.Other and < FieldKind.ContentLength))
        {
            _malformed = true;
            return;
        }

        if (kind is FieldKind.Other or FieldKind.Cookie)
        {
            _seen |= Seen.Regular;
            if (_isTrailer)
            {
                Head.AddTrailer(name, nameLength, value, valueLength);
                return;
            }

            if (kind == FieldKind.Cookie)
                _cookies++;
            if (Head.Count >= Head.MostFields)
                TooLarge = true;
            else
                Head.Add(name, nameLength, value, valueLength);
            return;
        }

        ReadOnlySpan<byte> text = Head.Bytes.AsSpan(value, valueLength);
        switch (kind)
        {
            case FieldKind.Method:
                Once(Seen.Method);
                Verb = Verbs.Parse(text);
                _malformed |= !Grammar.IsToken(text);
                break;
            case FieldKind.Path:
                Once(Seen.Path);
                _path = value;
                _pathSize = valueLength;
                break;
            case FieldKind.Scheme:
                Once(Seen.Scheme);
                _malformed |= valueLength == 0;
                break;
            case FieldKind.Authority:
                Once(Seen.Authority);
                _malformed |= !Grammar.IsAuthority(text);
                SetAuthority(value, valueLength);
                break;
            case FieldKind.Protocol:
                Once(Seen.Protocol);
                _asksForSocket = text.SequenceEqual("websocket"u8);
                break;
            case FieldKind.ContentLength:
                _seen |= Seen.Regular;
                _malformed |= _isTrailer || !Grammar.TryParseLength(text, out long length) || (_length >= 0 && _length != length);
                if (!_malformed)
                {
                    Grammar.TryParseLength(text, out _length);
                    Head.Add(name, nameLength, value, valueLength);
                }

                break;
            case FieldKind.Te when text.SequenceEqual("trailers"u8):
                _seen |= Seen.Regular;
                break;
            default:
                _malformed = true;
                break;
        }
    }

    private void Once(Seen what)
    {
        _malformed |= (_seen & (what | Seen.Regular)) != 0;
        _seen |= what;
    }

    /// <summary>Whether what came is a request (RFC 9113, 8.3).</summary>
    public bool IsValid()
    {
        if (_malformed)
            return false;
        if (_isTrailer)
            return true;
        const Seen Needed = Seen.Method | Seen.Path | Seen.Scheme;
        if ((_seen & Needed) != Needed || (RemoteEnded && _length > 0))
            return false;
        if ((_seen & Seen.Protocol) != 0)
        {
            if (Verb != Verb.Connect || (_seen & Seen.Authority) == 0)
                return false;
            if (_asksForSocket)
                Verb = Verb.Get; // that of the same request over HTTP/1.1
        }

        ReadOnlySpan<byte> target = Head.Bytes.AsSpan(_path, _pathSize);
        if (_pathSize == 0 || !Grammar.IsTarget(target) || (target[0] != '/' && !(Verb == Verb.Options && _pathSize == 1 && target[0] == '*')))
            return false;
        SetTarget(_path, _pathSize);
        if (_cookies > 1)
            JoinCookies();
        return true;
    }

    /// <summary>A client may cut its cookies into several fields, to compress each by itself; to a handler, they are one (RFC 9113, 8.2.3).</summary>
    private void JoinCookies()
    {
        Head head = Head;
        int start = head.Used, first = -1, count = 0;
        for (int i = 0; i < head.Count; i++)
        {
            Head.Field field = head.Fields[i];
            if (!head.NameOf(field).SequenceEqual("cookie"u8))
            {
                head.Fields[count++] = field;
                continue;
            }

            head.Ensure(head.Used + 2 + field.ValueLength);
            if (first < 0)
            {
                first = count++; // in the place of the first
                head.Fields[first] = field;
            }
            else
            {
                "; "u8.CopyTo(head.Bytes.AsSpan(head.Used));
                head.Used += 2;
            }

            head.Bytes.AsSpan(field.Value, field.ValueLength).CopyTo(head.Bytes.AsSpan(head.Used));
            head.Used += field.ValueLength;
        }

        head.Count = count;
        head.Fields[first].Value = start;
        head.Fields[first].ValueLength = head.Used - start;
    }

    public bool IsTargetTooLong => _pathSize > Head.MostTarget;

    // ---- The body of the request ----------------------------------------------------------------------------

    /// <summary>Bytes of the body, or its end. False: they are not those that were told. Whoever waits goes on, and the stream may be over after this.</summary>
    public bool Receive(ReadOnlySpan<byte> data, bool isLast)
    {
        _bodyReceived += data.Length;
        if (_length >= 0 && (_bodyReceived > _length || (isLast && _bodyReceived != _length)))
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
        if (_length > most)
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
                waiting = Wait(_readable);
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
                waiting = Wait(_readable);
            }
            finally
            {
                connection.Exit(taken);
            }

            await waiting.ConfigureAwait(false);
        }
    }

    /// <summary>Whether the WebSocket is to end, for the server stops: its reads give nothing more.</summary>
    public bool IsToldToStop { get; private set; }

    /// <summary>The server stops. A request is answered; a WebSocket would last.</summary>
    public void TellStop()
    {
        if (_socket is null || IsToldToStop)
            return;
        IsToldToStop = true;
        _readable.Set();
    }

    public override WebSocketLink? AcceptWebSocket(bool compresses = false)
    {
        if (!_asksForSocket || _started)
            return null;
        if (TryGetHeader("sec-websocket-version"u8, out ReadOnlySpan<byte> version) && !version.SequenceEqual("13"u8))
        {
            WriteField("sec-websocket-version"u8, "13"u8);
            Respond(400);
            return null;
        }

        int window = compresses ? MessageDeflate.Negotiate(this) : 0;
        if (window != 0)
        {
            Span<byte> answer = stackalloc byte[MessageDeflate.MostAnswer];
            WriteField("sec-websocket-extensions"u8, answer[..MessageDeflate.WriteAnswer(answer, window)]);
        }

        _socket = new Http2Pipe(this);
        Status = 200;
        Start(default, -1);
        return new WebSocketLink(_socket, _socket.Output, default, watch: null, window);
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
        // To a CONNECT, any 2xx says that it is open: a page that knows nothing of WebSockets does not say that
        int status = _asksForSocket && _socket is null && Status < 300 ? 400 : Status;
        connection.WriteHeaders(Id, status, contentType, Status is 204 or 304 ? -1 : length, _fields is null ? default : _fields.Written, isLast);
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
            Check(contentType, !body.IsEmpty);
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
            Check(contentType, !body.IsEmpty);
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
        Check(contentType, hasBody: false);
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
        else if (error is not null || _toWrite > 0)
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
