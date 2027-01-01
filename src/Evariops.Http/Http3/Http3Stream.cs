using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;
using Evariops.Http.WebSockets;
using static Evariops.Http.Hosting.ConnectionWatch;

namespace Evariops.Http.Http3;

/// <summary>
/// A request of HTTP/3 and its response, on a stream of their own (RFC 9114, 4). Its frames are read as whoever serves it asks for more, and nothing is
/// taken from the client otherwise. What is written leaves at once, and what is written meanwhile leaves together behind it.
/// </summary>
/// <remarks>
/// What is read is of whoever serves the request, one after the other. What is written is of the connection as soon as it is, for it is sent from there: that is done in its lane (<see cref="Http3Connection.Lane"/>), and a
/// handler that finds somebody else there leaves a copy of it.
/// </remarks>
internal sealed class Http3Stream(Http3Connection connection) : StreamExchange, IServesAgain
{
    private const int LeastBlock = 64 * 1024;   // of headers, that may come: twice what they may be, if that is more
    private const int MostWaiting = 64 * 1024;  // of what is written before its writer waits
    private const int MostAtOnce = 256 * 1024;  // of a body that stays where it is: a client has that long to take each
    private const int MostDrained = 256 * 1024; // of a body that nobody read
    private const int Ahead = 8;                // times what came of a body is what it has room for, up to what it is told to have: it is copied once then

    /// <summary>What is of one request, beside what each version has of them: made anew by <see cref="Begin"/>.</summary>
    private struct Turn
    {
        public IQuicStream Quic;

        // The request
        public int Given;                       // of what came, to whoever reads the body, until the next read
        public long Left;                       // of the frame that is being read
        public long Skips;                      // of one that is not known
        public long BodyReceived, GivenInAll;
        public long Ahead;                      // of that room, that nothing has come for yet: it counts too
        public bool HasClientEnded;             // what is left is in _in
        public bool HasTrailers, HasTold;
        public bool IsReading;                  // more of it is waited for
        public Patience Reads;
        public int Silent;                      // seconds
        public TaskCompletionSource? Told;       // whoever reads is to look again
        public Task<ReadOnlyMemory<byte>>? Pending; // the read of a WebSocket

        // The response, for whoever serves the request
        public bool HasStarted, IsWhole;
        public long ToWrite;

        // And in the lane
        public bool HasEnded, HasSentEnd, IsAborted, IsLeaving;
        public long Kept;                       // of the bytes below, as the connection counts them
        public long Leaving;                    // of those, the ones that leave now
        public TaskCompletionSource? AllLeft;
        public Task? Disposing;                 // of the stream of QUIC
        public Patience Writes;
    }

    private Turn _turn;

    /// <summary>The requests that it serves. What is left for one, or waits to go on with it, is of no other (<see cref="Claim"/>).</summary>
    public Turns Turns { get; } = new();

    // Memory that serves again, and is empty between two requests
    private readonly Arrived _in = new();
    private PooledBuffer? _whole;              // which the connection counts
    private PooledBuffer? _fields, _trailers;
    private readonly Unsent _out = new();
    private readonly Signal _writable = new(goesOnElsewhere: true);

    public long Id => _turn.Quic.Id;

    /// <summary>What its head takes of memory.</summary>
    public int HeadSize => Head.Bytes.Length;

    public bool IsAborted => _turn.IsAborted;

    internal override bool HasStarted => _turn.HasStarted;

    internal override long? ContentLength => Length >= 0 ? Length : RemoteEnded && _turn.BodyReceived == 0 ? 0 : null;

    public void Begin(IQuicStream quic)
    {
        BeginHead(isEnded: false);
        _turn = default;
        Turns.Next();
        _turn.Quic = quic;
        _turn.ToWrite = -1;
    }

    internal override ConnectionWatch Watch => connection.Watch;

    private Lane Lane => connection.Lane;

    private int MostBlock => Math.Max(LeastBlock, 2 * Watch.Limits.MaxRequestHeadersTotalSize);

    private protected override CancellationToken Leaving => _turn.Quic.ClientLeft;

    internal override Version Version => HttpVersion.Version30;

    /// <summary>In the lane, once a second: a client that is waited for too long loses this request, and no other.</summary>
    public void Look()
    {
        int reads = _turn.Reads.Pass(), writes = _turn.Writes.Pass();
        if (_turn.Reads.IsLate(_turn.Reads.What, reads))
        {
            if (_turn.Reads.What == For.Rest)
                _turn.Quic.AbortRead((long)Http3Error.None); // it has its response, and the rest is not wanted (RFC 9114, 4.1)
            else
                Reset(Http3Error.RequestCancelled);
        }
        else if (_turn.Writes.IsLate(_turn.Writes.What, writes))
        {
            Reset(Http3Error.RequestCancelled);
        }
        else if (_turn.Reads.What == For.Message && _turn.Writes.What == For.Nothing)
        {
            // A WebSocket that is silent for long is asked whether it is there, as over HTTP/2
            if (IsToBeAsked(++_turn.Silent))
                Ping();
            else if (IsGone(_turn.Silent))
                Reset(Http3Error.RequestCancelled);
        }
    }

    private void Ping()
    {
        if (_turn.IsAborted || _turn.HasEnded || !_turn.HasStarted)
            return;
        Write([(byte)Http3Frame.Data, (byte)WebSocketLink.PingFrame.Length, .. WebSocketLink.PingFrame]);
        Leave();
    }

    // ---- Frames ---------------------------------------------------------------------------------------------

    /// <summary>Reads the head of the request. False: there is none to serve, and the client knows it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> ReadHeadAsync()
    {
        var claim = new Claim(Turns);
        _turn.Reads.Waits(For.Head);
        try
        {
            long type = await NextFrameAsync().ConfigureAwait(false);
            if (type == Http3Frame.Data)
                throw new Http3Exception(Http3Error.FrameUnexpected, "A body comes before its head.");
            if (type < 0)
            {
                Reset(Http3Error.RequestIncomplete);
                return false;
            }

            if (_turn.Left > MostBlock)
            {
                GiveHeadUp();
                return true;
            }

            await BlockAsync().ConfigureAwait(false);
            using (await Lane.EnterAsync(claim)) // for the heads that the connection knows
            {
                if (TakeHead())
                    return true;
            }

            Reset(Http3Error.Message);
            return false;
        }
        catch (Exception e) when (IsOfClient(e))
        {
            Fail(e, Http3Error.RequestIncomplete);
            return false;
        }
        finally
        {
            _turn.Reads.Waits(For.Nothing);
        }
    }

    /// <summary>The head is there, whole. Gives whether it is that of a request.</summary>
    private bool TakeHead()
    {
        int length = (int)_turn.Left;
        RemoteEnded = _turn.HasClientEnded && _in.Length == length;
        bool isValid = connection.TryTell(_in.Span[..length], RemoteEnded, this);
        if (!isValid)
        {
            QpackDecoder.Decode(_in.Span[..length], this);
            isValid = IsValid() && HasOneAuthority();
            if (isValid)
                connection.Read(_in.Span[..length], RemoteEnded, this);
        }

        _in.Consume(length);
        _turn.Left = 0;
        return isValid;
    }

    /// <summary>A request says which host it is for, and says one (RFC 9114, 4.3.1).</summary>
    private bool HasOneAuthority()
    {
        ReadOnlySpan<byte> authority = Authority;
        return !authority.IsEmpty && (!TryGetHeader("host"u8, out ReadOnlySpan<byte> host) || System.Text.Ascii.EqualsIgnoreCase(host, authority));
    }

    private protected override Exception TooMuch() => new Http3Exception(Http3Error.ExcessiveLoad, "The headers are too large.");

    /// <summary>What the client did, or what became of its connection, rather than an error of whoever serves it.</summary>
    private static bool IsOfClient(Exception e) => e is Http3Exception or HeaderBlockException || HttpEngine.IsEnd(e);

    /// <summary>Nothing more can be read: the connection ends for what breaks the protocol, and this stream alone for the rest.</summary>
    private void Fail(Exception e, Http3Error error)
    {
        if (e is Http3Exception wrong)
            connection.Fail(wrong.Error);
        else if (e is HeaderBlockException)
            connection.Fail(Http3Error.QpackDecompression);
        else if (!_turn.IsAborted)
            connection.GivenUp();
        Reset(error);
    }

    private static Http3Exception Cut() => new(Http3Error.Frame, "A frame is cut.");

    private static Http3Exception Unexpected() => new(Http3Error.FrameUnexpected, "A frame is not in its place.");

    /// <summary>Goes on to the next frame of a request, whose length is left to read then. Below 0: there is none.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<long> NextFrameAsync()
    {
        while (true)
        {
            if (_turn.Skips > 0)
            {
                int skipped = (int)Math.Min(_turn.Skips, _in.Length);
                _in.Consume(skipped);
                _turn.Skips -= skipped;
                if (_turn.Skips == 0)
                    continue;
            }
            else if (Varint.TryRead(_in.Span, out long type, out int first) && Varint.TryRead(_in.Span[first..], out long length, out int second))
            {
                _in.Consume(first + second);
                if (type is Http3Frame.Data or Http3Frame.Headers)
                {
                    _turn.Left = length;
                    return type;
                }

                if (Http3Frame.IsKnown(type))
                    throw Unexpected();
                connection.Noise(1);
                _turn.Skips = length;
                continue;
            }

            if (await PullAsync().ConfigureAwait(false))
                continue;
            if (!IsToldToStop && (_in.Length > 0 || _turn.Skips > 0))
                throw Cut();
            return -1;
        }
    }

    /// <summary>Over once a block of headers is there, whole.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask BlockAsync()
    {
        while (_in.Length < _turn.Left)
        {
            if (!await PullAsync().ConfigureAwait(false))
                throw Cut();
        }
    }

    /// <summary>Whoever goes on once the handler is done is told so, and has nothing more to do with the connection.</summary>
    private void ThrowIfOver(int number)
    {
        if (number != Number)
            throw Aborted();
    }

    /// <summary>Takes what came since. False: the client has ended its side, or a WebSocket is told to stop.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> PullAsync()
    {
        if (_turn.HasClientEnded)
            return false;
        if (_turn.HasStarted)
            Flush(); // the client may wait for the head of the response, to go on
        int number = Number;
        ReadOnlyMemory<byte> piece;
        _in.Keep();
        if (IsSocket)
        {
            Task<ReadOnlyMemory<byte>> reading = _turn.Pending ??= _turn.Quic.ReadAsync().AsTask();
            if (!reading.IsCompleted && await Task.WhenAny(reading, Told.Task).ConfigureAwait(false) != reading)
                return false; // the read goes on
            piece = await reading.ConfigureAwait(false);
            ThrowIfOver(number);
            _turn.Pending = null;
        }
        else
        {
            _turn.IsReading = true;
            piece = await _turn.Quic.ReadAsync().ConfigureAwait(false);
            ThrowIfOver(number);
            _turn.IsReading = false;
        }

        _in.Add(piece);
        _turn.HasClientEnded = piece.IsEmpty || _turn.Quic.IsEnded;
        return !piece.IsEmpty;
    }

    /// <summary>Done once a WebSocket is told to stop: its reader, or whoever tells it, makes it.</summary>
    private TaskCompletionSource Told => _turn.Told ?? Interlocked.CompareExchange(ref _turn.Told, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null) ?? _turn.Told;

    private protected override void WakeReader() => Told.TrySetResult();

    // ---- The body of the request ----------------------------------------------------------------------------

    internal override ValueTask<ReadOnlyMemory<byte>> ReadWholeAsync(int most)
    {
        if (Length > most)
            RequestException.ThrowTooLarge(most);
        return RemoteEnded ? default : ReadWhole(most);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadWhole(int most)
    {
        var claim = new Claim(Turns);
        PooledBuffer whole = _whole ??= new PooledBuffer();
        _turn.Reads.BodyBegins();
        while (await ReadHereAsync(For.Body).ConfigureAwait(false) is { IsEmpty: false } piece)
        {
            if (whole.Length + piece.Length > most)
                RequestException.ThrowTooLarge(most);
            if (whole.Length == 0 && _turn.HasClientEnded && _turn.Left == 0 && _in.Length == piece.Length && (Length < 0 || Length == _turn.BodyReceived))
            {
                RemoteEnded = true;
                await Lane.OutAsync();
                return piece; // it is in one piece where it was received, as most are
            }

            bool hasRoom;
            using (await Lane.EnterAsync(claim))
                hasRoom = TryMakeRoom(whole, piece.Length);
            if (!hasRoom)
                RequestException.Throw(503, "There is no memory left for a body that does not come whole.");
            whole.Write(piece.Span);
        }

        await Lane.OutAsync();
        return whole.WrittenMemory;
    }

    /// <summary>
    /// Room for so many bytes more of a body. When it is told how many there will be, it has some for those too, a few times what came: that counts as if it had come. False: there is no memory left for what came.
    /// </summary>
    private bool TryMakeRoom(PooledBuffer whole, int more)
    {
        long known = Math.Min(_turn.Ahead, more);
        if (!connection.TryHold(more - known))
            return false;
        _turn.Ahead -= known;
        if (whole.Free >= more)
            return true;
        long come = whole.Length + more, ahead = Math.Min(Length, Ahead * come) - come;
        if (ahead > 0 && connection.TryHold(ahead))
        {
            _turn.Ahead += ahead;
            whole.GetSpan((int)(more + ahead));
        }

        return true;
    }

    /// <summary>
    /// A client may stream for as long as it likes, and is late when nothing at all comes. It has to be quicker with what it told the length of, or has begun: a body, or a large message of a WebSocket.
    /// </summary>
    internal override ValueTask<ReadOnlyMemory<byte>> ReadAsync()
    {
        if (IsSocket)
            return ReadAsync(IsInsideMessage ? For.RestOfMessage : For.Message);
        if (Length > MostOfBody)
            RequestException.ThrowTooLarge(MostOfBody);
        return ReadAsync(Length >= 0 ? For.Body : For.More);
    }

    public override void WaitsForRestOfMessage(bool isWaited)
    {
        base.WaitsForRestOfMessage(isWaited);
        _turn.Reads.BodyBegins();
    }

    private ValueTask<ReadOnlyMemory<byte>> ReadAsync(For what)
    {
        ValueTask<ReadOnlyMemory<byte>> reading = ReadHereAsync(what);
        return reading.IsCompletedSuccessfully && !Lane.KeepsHandlersOut ? reading : ReadOutAsync(reading);
    }

    /// <summary>A handler is not to go on where somebody else has read for it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadOutAsync(ValueTask<ReadOnlyMemory<byte>> reading)
    {
        try
        {
            return await reading.ConfigureAwait(false);
        }
        finally
        {
            await Lane.OutAsync();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadHereAsync(For what)
    {
        if (IsToldToStop)
            return default; // before anything else: a read may still be going on
        _in.Consume(_turn.Given);
        _turn.Given = 0;
        if (RemoteEnded)
            return default;
        if (_turn.IsAborted)
            throw Aborted();
        TellToSend();
        int number = Number;
        _turn.Silent = 0;
        _turn.Reads.Waits(what);
        try
        {
            _turn.Given = await NextPieceAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (IsOfClient(e))
        {
            ThrowIfOver(number);
            Fail(e, Http3Error.RequestCancelled);
            throw Aborted();
        }
        finally
        {
            _turn.Reads.Waits(For.Nothing);
        }

        _turn.Reads.Received(_turn.Given);
        if (what == For.More && (_turn.GivenInAll += _turn.Given) > MostOfBody)
            RequestException.ThrowTooLarge(MostOfBody); // the others are bounded by the length that they told, or by who reads them whole
        return _in.Memory[.._turn.Given];
    }

    /// <summary>How many of the first bytes that wait are of the body, or 0: it is over.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> NextPieceAsync()
    {
        while (true)
        {
            if (_turn.Left > 0)
            {
                if (_in.Length > 0)
                {
                    int count = (int)Math.Min(_turn.Left, _in.Length);
                    _turn.Left -= count;
                    return count;
                }

                if (await PullAsync().ConfigureAwait(false))
                    continue;
                return IsToldToStop ? 0 : throw Cut();
            }

            switch (await NextFrameAsync().ConfigureAwait(false))
            {
                case Http3Frame.Data when _turn.HasTrailers:
                case Http3Frame.Headers when _turn.HasTrailers || IsSocket:
                    throw Unexpected();
                case Http3Frame.Data:
                    if (_turn.Left == 0)
                        connection.Noise(1);
                    if ((_turn.BodyReceived += _turn.Left) > Length && Length >= 0)
                        throw Malformed();
                    break;
                case Http3Frame.Headers:
                    if (_turn.Left > MostBlock)
                        throw TooMuch();
                    _turn.HasTrailers = true;
                    ExpectTrailers();
                    await BlockAsync().ConfigureAwait(false);
                    QpackDecoder.Decode(_in.Span[..(int)_turn.Left], this);
                    _in.Consume((int)_turn.Left);
                    _turn.Left = 0;
                    CheckTrailers();
                    if (!IsValid())
                        throw Malformed();
                    break;
                default:
                    if (IsToldToStop)
                        return 0;
                    if (Length >= 0 && _turn.BodyReceived != Length)
                        throw Malformed();
                    RemoteEnded = true;
                    return 0;
            }
        }
    }

    private IOException Malformed()
    {
        Reset(Http3Error.Message);
        return Aborted();
    }

    /// <summary>The body is waited for: a client that asked whether to send it is told to (RFC 9110, 10.1.1).</summary>
    private void TellToSend()
    {
        if (_turn.HasTold)
            return;
        _turn.HasTold = true;
        if (_turn.HasStarted || _in.Length > 0 || _turn.HasClientEnded || !AsksWhetherToSend)
            return;
        Lane.Do(static s =>
        {
            s.Write([(byte)Http3Frame.Headers, 4, 0, 0, 0xFF, 0]);
            s.Leave();
        }, this);
    }

    // ---- The response ---------------------------------------------------------------------------------------

    private protected override void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => WriteField(_fields ??= new PooledBuffer(), name, value);

    internal override void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => WriteField(_trailers ??= new PooledBuffer(), name, value);

    private static void WriteField(PooledBuffer fields, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) =>
        fields.Advance(QpackEncoder.WriteField(fields.GetSpan(name.Length + value.Length + 16), name, value));

    /// <summary>The head, and what the frame of the body begins with when there is one.</summary>
    private void WriteHead(ReadOnlySpan<byte> contentType, long length, bool hasBody)
    {
        const int FrameHeader = 5;
        if (Status is 204 or 304)
            length = -1;
        Log?.Sends(contentType, length);
        ReadOnlySpan<byte> others = _fields is null ? default : _fields.Written;
        Span<byte> span = _out.GetSpan(FrameHeader + QpackEncoder.MostBytes(contentType.Length) + others.Length + 1 + Varint.MostBytes);
        int size = QpackEncoder.Write(span[FrameHeader..], StatusToTell, contentType, length);
        others.CopyTo(span[(FrameHeader + size)..]);
        size += others.Length;
        span[0] = (byte)Http3Frame.Headers;
        BinaryPrimitives.WriteUInt32BigEndian(span[1..], 0x8000_0000 | (uint)size); // of four bytes whatever it is: it is known last
        size += FrameHeader;
        if (hasBody)
        {
            span[size] = (byte)Http3Frame.Data;
            size += 1 + Varint.Write(span[(size + 1)..], length);
        }

        _out.Advance(size);
        Keep(size);
        _fields?.Release();
        _turn.HasStarted = true;
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        _out.Write(bytes);
        Keep(bytes.Length);
    }

    internal override void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (_turn.IsAborted)
            return;
        Check(contentType, !body.IsEmpty, _turn.HasStarted);
        _turn.HasStarted = _turn.IsWhole = true;
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                RespondHere(contentType, body);
            return;
        }

        Unsent copy = s_bodies.Take();
        copy.Write(body);
        _ = RespondLater(contentType.ToArray(), copy);
    }

    private void RespondHere(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (_turn.IsAborted)
            return;
        bool hasBody = !body.IsEmpty && Verb != Verb.Head;
        if (hasBody && !TryKeep(body.Length))
        {
            Refuse();
        }
        else
        {
            WriteHead(contentType, body.Length, hasBody);
            if (hasBody)
                _out.Write(body);
        }

        _turn.HasEnded = true;
        Leave();
    }

    internal override int WorthKeeping => Unsent.WorthShowing;

    private protected override void RespondPieces(ReadOnlySpan<byte> contentType, Unsent body)
    {
        if (!_turn.IsAborted)
        {
            Check(contentType, hasBody: true, _turn.HasStarted);
            _turn.HasStarted = _turn.IsWhole = true;
            if (Lane.TryEnter(out Lane.Turn turn))
            {
                using (turn)
                    RespondHere(contentType, body);
            }
            else
            {
                Unsent copy = s_bodies.Take();
                body.MoveTo(copy);
                _ = RespondLater(contentType.ToArray(), copy);
            }
        }

        body.GiveUp();
    }

    private void RespondHere(ReadOnlySpan<byte> contentType, Unsent body)
    {
        if (_turn.IsAborted)
            return;
        bool hasBody = body.Length > 0 && Verb != Verb.Head;
        if (!hasBody)
        {
            WriteHead(contentType, body.Length, hasBody: false);
        }
        else if (TryKeep(body.Held))
        {
            WriteHead(contentType, body.Length, hasBody: true);
            body.MoveTo(_out);
        }
        else
        {
            Refuse();
        }

        _turn.HasEnded = true;
        Leave();
    }

    /// <summary>Somebody else is in the lane, who does it. The end of the request, and whatever else is of the stream, comes behind.</summary>
    private async Task RespondLater(byte[] contentType, Unsent body)
    {
        using (await Lane.EnterAsync(new Claim(Turns)))
            RespondHere(contentType, body);
        body.GiveUp();
        s_bodies.Give(body);
    }

    /// <summary>There is no memory left for the response to wait in.</summary>
    private void Refuse()
    {
        _fields?.Release();
        Status = 503;
        WriteHead(default, 0, hasBody: false);
    }

    internal override void Start(ReadOnlySpan<byte> contentType, long length)
    {
        Check(contentType, hasBody: false, _turn.HasStarted);
        if (HasNoBody)
            length = 0;
        (_turn.HasStarted, _turn.ToWrite) = (true, length);
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                StartHere(contentType, length);
        }
        else
        {
            _ = StartLater(contentType.ToArray(), length);
        }
    }

    private void StartHere(ReadOnlySpan<byte> contentType, long length)
    {
        if (!_turn.IsAborted)
            WriteHead(contentType, length, hasBody: false);
    }

    private async Task StartLater(byte[] contentType, long length)
    {
        using (await Lane.EnterAsync(new Claim(Turns)))
            StartHere(contentType, length);
    }

    internal override ValueTask WriteAsync(BodyPiece piece)
    {
        CheckPiece(_turn.HasStarted && !_turn.IsWhole);
        if (piece.Length == 0 || Verb == Verb.Head)
        {
            piece.GiveBack();
            return default;
        }

        if (_turn.IsAborted)
        {
            piece.GiveBack();
            throw Aborted();
        }

        if (_turn.ToWrite >= 0 && (_turn.ToWrite -= piece.Length) < 0)
        {
            piece.GiveBack();
            throw new InvalidOperationException("The response is longer than was told.");
        }

        if (!Lane.TryEnter(out Lane.Turn turn))
            return WriteLater(piece);
        using (turn)
        {
            if (TryBeginPiece(piece.Length))
            {
                piece.AddTo(_out);
                return WriteHere();
            }
        }

        piece.GiveBack();
        throw Aborted();
    }

    /// <summary>In the lane. False: the client has left, or there is no memory left for it to wait in.</summary>
    private bool TryBeginPiece(long length)
    {
        if (_turn.IsAborted)
            return false;
        if (!TryKeep(length))
        {
            Reset(Http3Error.ExcessiveLoad);
            return false;
        }

        Span<byte> header = stackalloc byte[1 + Varint.MostBytes];
        header[0] = (byte)Http3Frame.Data;
        Write(header[..(1 + Varint.Write(header[1..], length))]);
        return true;
    }

    private ValueTask WriteHere()
    {
        ValueTask room = _out.Held >= MostWaiting ? _writable.Wait() : default;
        Leave();
        return room;
    }

    private ValueTask WriteLater(BodyPiece piece)
    {
        Unsent copy = s_bodies.Take();
        piece.AddTo(copy); // of which nothing is kept once this returns
        return WriteLater(copy);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteLater(Unsent copy)
    {
        ValueTask room = default;
        bool isThere;
        using (await Lane.EnterAsync(new Claim(Turns)))
        {
            isThere = TryBeginPiece(copy.Length);
            if (isThere)
            {
                copy.MoveTo(_out);
                room = WriteHere();
            }
        }

        copy.GiveUp();
        s_bodies.Give(copy);
        await room.ConfigureAwait(false);
        await Lane.OutAsync();
        if (!isThere)
            throw Aborted();
    }

    internal override ValueTask FlushAsync()
    {
        Flush();
        return default;
    }

    private void Flush() => Lane.Do(static s => s.Leave(), this);

    /// <summary>
    /// In its turn: the handler is done, and so is the response. Gives whether the stream is over with that, as most are, for all of the request has come and all of the response has left. Otherwise <see cref="EndAsync"/> has
    /// the rest.
    /// </summary>
    public bool End(Exception? error)
    {
        IsLost |= _writable.IsAwaited;
        _writable.Fail(this, static _ => Aborted()); // whoever still waits there has lost his request
        if (!_turn.IsAborted)
        {
            if (!_turn.HasStarted)
            {
                if (error is not null)
                    _fields?.Release();
                RespondTo(error);
            }
            else if (!_turn.HasEnded)
            {
                if (error is not null || (_turn.ToWrite > 0 && Verb != Verb.Head))
                    Reset(Http3Error.InternalError); // it is not whole, and the client has to see that
                else
                    EndBody();
            }
        }

        if (_turn.IsLeaving)
            _turn.AllLeft = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_turn.IsLeaving || _turn.IsReading || _turn.Pending is not null || !(_turn.HasClientEnded || _turn.IsAborted))
            return false;
        _turn.Disposing = _turn.Quic.DisposeAsync().AsTask();
        return _turn.Disposing.IsCompletedSuccessfully;
    }

    /// <summary>Over once the client has all of the response, or none of it can reach it any more, and the stream is over.</summary>
    public async ValueTask EndAsync()
    {
        var claim = new Claim(Turns);
        if (_turn.AllLeft is { } leaving)
            await leaving.Task.ConfigureAwait(false);
        try
        {
            if (_turn.Disposing is null)
                await DrainAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
            // The client gave it up, or was told to: it has its response
        }

        try
        {
            using (await Lane.EnterAsync(claim))
                _turn.Disposing ??= _turn.Quic.DisposeAsync().AsTask();
            await _turn.Disposing.ConfigureAwait(false);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
        }
    }

    private void EndBody()
    {
        if (_trailers is { Length: > 0 })
        {
            Span<byte> header = stackalloc byte[1 + Varint.MostBytes];
            header[0] = (byte)Http3Frame.Headers;
            Write(header[..(1 + Varint.Write(header[1..], _trailers.Length + 2))]);
            Write([0, 0]); // it needs nothing of a table of the client's
            Write(_trailers.Written);
        }

        _turn.HasEnded = true;
        Leave();
    }

    /// <summary>
    /// The client may still be sending a body that nobody read, or just its end. It has a few seconds, and what comes is dropped: told that it is not
    /// wanted, some would take their whole request for refused.
    /// </summary>
    private async ValueTask DrainAsync()
    {
        if (_turn.IsReading)
        {
            await RefuseRestAsync().ConfigureAwait(false); // its handler gave up waiting for the body, and nobody else can read it meanwhile
            return;
        }

        _turn.Reads.Waits(For.Rest);
        try
        {
            if (_turn.Pending is { } reading)
            {
                _turn.Pending = null;
                _turn.HasClientEnded = (await reading.ConfigureAwait(false)).IsEmpty;
            }

            _in.Release();
            for (long drained = 0; !_turn.HasClientEnded && !_turn.IsAborted;)
            {
                int count = (await _turn.Quic.ReadAsync().ConfigureAwait(false)).Length;
                _turn.HasClientEnded = count == 0;
                if ((drained += count) <= MostDrained)
                    continue;
                await RefuseRestAsync().ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            _turn.Reads.Waits(For.Nothing);
        }
    }

    private async ValueTask RefuseRestAsync()
    {
        using (await Lane.EnterAsync(new Claim(Turns)))
            _turn.Quic.AbortRead((long)Http3Error.None);
    }

    /// <summary>In the lane. Gives back all that it holds. Nobody uses the stream any more.</summary>
    public void Release()
    {
        ReleaseHead();
        _in.Release();
        connection.HoldsNoMore((_whole?.Length ?? 0) + _turn.Ahead);
        _turn.Ahead = 0;
        _whole?.Release();
        _fields?.Release();
        _trailers?.Release();
        _out.GiveUp();
        connection.HoldsNoMore(_turn.Kept);
        _turn.Kept = 0;
        if (!IsLost)
            _turn.Quic.Leave();
        _turn.Quic = null!;
        Turns.Next();
    }

    private static ClientGoneException Aborted() => new("The stream was reset.");

    /// <summary>Any thread. The stream is over, before its response: whoever waits for it learns it.</summary>
    public void Reset(Http3Error error)
    {
        if (Lane.IsHere)
            ResetHere(error); // before what was left: none of it is of use any more
        else
            Lane.Do(s => s.ResetHere(error), this);
    }

    private void ResetHere(Http3Error error)
    {
        if (_turn.IsAborted)
            return;
        _turn.IsAborted = true;
        _writable.Fail(this, static _ => Aborted());
        _turn.Quic.AbortWrite((long)error);
        _turn.Quic.AbortRead((long)error);
    }

    // ---- What sends -----------------------------------------------------------------------------------------

    /// <summary>So many bytes more are to be kept until the client takes them: the connection counts those of all its streams. False: there is no room for them.</summary>
    private bool TryKeep(long bytes)
    {
        if (!connection.TryHold(bytes))
            return false;
        _turn.Kept += bytes;
        return true;
    }

    /// <summary>The same for what is small: it is kept whatever there is.</summary>
    private void Keep(long bytes)
    {
        connection.Holds(bytes);
        _turn.Kept += bytes;
    }

    /// <summary>Has what was written leave, unless something leaves already: that takes it along.</summary>
    private void Leave()
    {
        if (_turn.IsLeaving)
            return;
        try
        {
            while (Next(out QuicPiece next))
            {
                ValueTask room = _turn.Quic.WriteAsync(next);
                if (room.IsCompletedSuccessfully)
                    continue;
                _turn.IsLeaving = true;
                _turn.Writes.Waits(For.Room);
                _ = LeaveAsync(room);
                return;
            }
        }
        catch (Exception e)
        {
            CannotLeave(e);
        }
    }

    /// <summary>The same, when the client is to take some of it first.</summary>
    private async Task LeaveAsync(ValueTask room)
    {
        var claim = new Claim(Turns);
        Exception? error = null;
        try
        {
            await room.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e;
        }

        using (await Lane.EnterAsync(claim))
        {
            _turn.Writes.Waits(For.Nothing);
            _turn.IsLeaving = false;
            if (error is null)
                Leave();
            else
                CannotLeave(error);
            if (!_turn.IsLeaving)
                _turn.AllLeft?.TrySetResult();
        }
    }

    private void CannotLeave(Exception error)
    {
        if (!HttpEngine.IsEnd(error))
        {
            Reset(Http3Error.InternalError);
            connection.Break(error);
        }
        else
        {
            if (!_turn.IsAborted)
                connection.GivenUp();
            Reset(Http3Error.RequestCancelled); // the client is gone, or wants no more of it
        }

        Next(out _); // which finds that it is over
    }

    /// <summary>What is to leave next. False: nothing is.</summary>
    private bool Next(out QuicPiece next)
    {
        next = default;
        if (_turn.Leaving > 0)
        {
            connection.HoldsNoMore(_turn.Leaving);
            _turn.Kept -= _turn.Leaving;
            _turn.Leaving = 0;
        }

        if (_turn.IsAborted || (_out.Length == 0 && (!_turn.HasEnded || _turn.HasSentEnd)))
            return false;
        ReadOnlyMemory<byte> bytes = default;
        byte[]? array = null;
        if (_out.Length > 0)
            bytes = _out.Take(MostAtOnce, out array);
        if (array is not null)
            _turn.Leaving = bytes.Length;
        if (_out.Held < MostWaiting)
            _writable.Set(); // whoever waits for room writes more while this leaves
        _turn.HasSentEnd = _turn.HasEnded && _out.Length == 0;
        next = new QuicPiece(bytes, array, _turn.HasSentEnd, IsFollowed: _out.Length > 0);
        return true;
    }
}
