using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Protocol;

/// <summary>
/// A request that is a stream among others, as HTTP/2 and HTTP/3 have them: what is a head of one, how its pieces make those of HTTP/1.1, and the
/// WebSocket that it may become. How its bytes come and go is of each version.
/// </summary>
/// <remarks>
/// What is written is of the connection as soon as it is, for it is sent from there: that is done in its <see cref="Lane"/>, by what each version has that ends with <c>Here</c>. A handler that finds somebody else there
/// leaves what it has written, and goes its way.
/// </remarks>
/// <param name="lane">That of its connection.</param>
internal abstract class StreamExchange(Lane lane) : ExchangeCore, IFieldSink, IServesAgain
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

    /// <summary>What is of one request, as in each other version (<see cref="Exchange"/>): made anew as the next one begins on the same stream object.</summary>
    private struct Turn
    {
        public Seen Seen;
        public bool IsMalformed, IsTrailer, IsHeadTooLarge, AreTrailersTooLarge, HasRemoteEnded;
        public bool AsksForSocket;     // an extended CONNECT (RFC 8441, RFC 9220)
        public StreamPipe? Socket;     // that was accepted
        public WebSocketLink? Link;
        public int MostListSize, ListSize, Path, PathSize;
        public long Length;            // of the body, -1: not told
        public int ToAsk, ToAnswer;    // seconds
        public bool IsInsideMessage, IsToldToStop;

        // The response, as whoever serves the request has said it: it may not have been written yet
        public bool HasStarted, IsWhole;
        public long ToWrite;           // of a body whose length was told, or below 0

        public bool IsAborted;         // in the lane: it is over before its response
    }

    private Turn _turn;

    /// <summary>The client has ended its side, and all that it sent has come.</summary>
    public ref bool RemoteEnded => ref _turn.HasRemoteEnded;

    /// <summary>Whether its head is larger than is read: it is not served, whatever comes behind it.</summary>
    public bool IsHeadTooLarge => _turn.IsHeadTooLarge;

    /// <summary>The same of what comes behind its body. That may be there before its handler begins, and is told to whoever reads it.</summary>
    public bool AreTrailersTooLarge => _turn.AreTrailersTooLarge;

    /// <summary>
    /// Whether this serves no other request, ever: somebody still waited here for something of one whose handler was done, a read or a write that it has given up, and goes on with what it finds here; or it was a WebSocket,
    /// that an application may have kept. There are few of either, and another stream is soon made.
    /// </summary>
    public bool IsLost { get; protected set; }

    /// <summary>A read that is not over goes on with this, at any moment: it may have what it waited for already.</summary>
    internal override void EndTurn()
    {
        base.EndTurn();
        IsLost |= IsReading;
    }

    /// <summary>The head is larger than is read: what it asks is not known.</summary>
    protected void GiveHeadUp() => _turn.IsHeadTooLarge = true;

    /// <summary>There is more of what is read now than there may be: of the head, or of what comes behind the body.</summary>
    private void IsTooMuch()
    {
        if (_turn.IsTrailer)
            _turn.AreTrailersTooLarge = true;
        else
            _turn.IsHeadTooLarge = true;
    }

    /// <summary>The length that the client gave to the body, or -1.</summary>
    protected long Length => _turn.Length;

    protected void BeginHead(bool isEnded)
    {
        Turns.Next();
        Head = RentHead();
        BeginTurn();
        _turn = default;
        _turn.HasRemoteEnded = isEnded;
        _turn.MostListSize = Watch.Limits.MaxRequestHeadersTotalSize;
        _turn.Length = _turn.ToWrite = -1;
    }

    /// <summary>The memory for a head, and what becomes of it afterwards.</summary>
    private protected virtual Head RentHead() => Head.Rent();

    private protected virtual void ReturnHead(Head head) => head.Return();

    /// <summary>The request is over, and nothing is done for it from here on.</summary>
    protected void ReleaseHead()
    {
        Turns.Next();
        if (Head is not null)
            ReturnHead(Head);
        Head = null!;
        _turn.Link?.Dispose(); // if whoever served it did not
        _turn.Link = null;
        _turn.Socket?.Release();
        _turn.Socket = null;
    }

    /// <summary>What a head has said, once it was found to be that of a request.</summary>
    internal struct Said
    {
        public Asked Asked;
        public long Length;
        public int PathSize;
    }

    /// <summary>What its head has said, for the next one that is the same. None, of a request that is not like most.</summary>
    public bool TryTell(out Said said)
    {
        said = new Said { Asked = WhatIsAsked, Length = _turn.Length, PathSize = _turn.PathSize };
        return !_turn.IsHeadTooLarge && !_turn.AsksForSocket && !_turn.IsTrailer;
    }

    /// <summary>It is as if that head had come, and had been read: its bytes and its fields are there (<see cref="Head"/>).</summary>
    public void Hear(in Said said)
    {
        WhatIsAsked = said.Asked;
        _turn.Length = said.Length;
        _turn.PathSize = said.PathSize;
    }

    /// <summary>What ends the connection of a client that sends headers without end.</summary>
    private protected abstract Exception TooMuch();

    Head IFieldSink.Head => Head;

    public void ExpectTrailers()
    {
        _turn.IsTrailer = true;
        _turn.ListSize = 0;
    }

    /// <summary>For whoever comes to the end of the body: what is behind it is not whole when there was too much of it.</summary>
    protected void CheckTrailers()
    {
        if (_turn.AreTrailersTooLarge)
            RequestException.Throw(431, "The trailers are too large.");
    }

    public bool Counts(int length)
    {
        if ((_turn.ListSize += length + 32) <= _turn.MostListSize)
            return true;
        IsTooMuch();
        return _turn.ListSize <= _turn.MostListSize * 4 ? false : throw TooMuch();
    }

    public void Add(FieldKind kind, int name, int nameLength, int value, int valueLength, bool isValueValid)
    {
        if (!isValueValid || (_turn.IsTrailer && kind is > FieldKind.Other and < FieldKind.ContentLength))
        {
            _turn.IsMalformed = true;
            return;
        }

        if (kind is FieldKind.Other or FieldKind.Cookie)
        {
            _turn.Seen |= Seen.Regular;
            if (_turn.IsTrailer)
            {
                if (Head.TrailerCount >= Head.MostFields)
                    IsTooMuch();
                else
                    Head.AddTrailer(name, nameLength, value, valueLength);
                return;
            }

            if (Head.CameCount >= Head.MostFields)
                IsTooMuch();
            else if (kind == FieldKind.Cookie)
                Head.AddCookies(name, nameLength, value, valueLength);
            else
                Head.Add(name, nameLength, value, valueLength);
            return;
        }

        ReadOnlySpan<byte> text = Head.Bytes.AsSpan(value, valueLength);
        switch (kind)
        {
            case FieldKind.Method:
                Once(Seen.Method);
                SetVerb(text);
                _turn.IsMalformed |= !Grammar.IsToken(text);
                break;
            case FieldKind.Path:
                Once(Seen.Path);
                _turn.Path = value;
                _turn.PathSize = valueLength;
                break;
            case FieldKind.Scheme:
                Once(Seen.Scheme);
                _turn.IsMalformed |= !Grammar.IsScheme(text);
                break;
            case FieldKind.Authority:
                Once(Seen.Authority);
                _turn.IsMalformed |= !Grammar.IsAuthority(text);
                SetAuthority(value, valueLength);
                break;
            case FieldKind.Protocol:
                Once(Seen.Protocol);
                _turn.AsksForSocket = text.SequenceEqual("websocket"u8);
                break;
            case FieldKind.ContentLength:
                _turn.Seen |= Seen.Regular;
                _turn.IsMalformed |= _turn.IsTrailer || !Grammar.TryParseLength(text, out long length) || (_turn.Length >= 0 && _turn.Length != length);
                if (!_turn.IsMalformed)
                {
                    Grammar.TryParseLength(text, out _turn.Length);
                    Head.Add(name, nameLength, value, valueLength);
                }

                break;
            case FieldKind.Te when text.SequenceEqual("trailers"u8):
                _turn.Seen |= Seen.Regular;
                break;
            default:
                _turn.IsMalformed = true;
                break;
        }
    }

    private void Once(Seen what)
    {
        _turn.IsMalformed |= (_turn.Seen & (what | Seen.Regular)) != 0;
        _turn.Seen |= what;
    }

    /// <summary>Whether what came is a request (RFC 9113, 8.3).</summary>
    public bool IsValid()
    {
        if (_turn.IsMalformed)
            return false;
        if (_turn.IsTrailer)
            return true;
        const Seen Needed = Seen.Method | Seen.Path | Seen.Scheme;
        if ((_turn.Seen & Needed) != Needed || (RemoteEnded && _turn.Length > 0))
            return false;
        if ((_turn.Seen & Seen.Protocol) != 0)
        {
            if (Verb != Verb.Connect || (_turn.Seen & Seen.Authority) == 0)
                return false;
            if (_turn.AsksForSocket)
                Verb = Verb.Get; // that of the same request over HTTP/1.1
        }
        else if (Verb == Verb.Connect)
        {
            return false; // one of a tunnel says no path
        }

        ReadOnlySpan<byte> target = Head.Bytes.AsSpan(_turn.Path, _turn.PathSize);
        if (_turn.PathSize == 0 || !Grammar.IsTarget(target) || (target[0] != '/' && !(Verb == Verb.Options && _turn.PathSize == 1 && target[0] == '*')))
            return false;
        SetTarget(_turn.Path, _turn.PathSize);
        return true;
    }

    public bool IsTargetTooLong => _turn.PathSize > Watch.Limits.MaxRequestLineSize;

    /// <summary>Whether the client waits to be told before it sends its body.</summary>
    protected bool AsksWhetherToSend => TryGetHeader("expect"u8, out ReadOnlySpan<byte> expected) && System.Text.Ascii.EqualsIgnoreCase(expected, "100-continue"u8);

    /// <summary>To a CONNECT, any 2xx says that it is open: a page that knows nothing of WebSockets does not say that.</summary>
    protected int StatusToTell => _turn.AsksForSocket && _turn.Socket is null && Status < 300 ? 400 : Status;

    // ---- The response -----------------------------------------------------------------------------------------

    /// <summary>The requests that it serves. What is left for one, or waits to go on with it, is of no other (<see cref="Claim"/>).</summary>
    public Turns Turns { get; } = new();

    /// <summary>That of its connection.</summary>
    private protected Lane Lane => lane;

    public bool IsAborted => _turn.IsAborted;

    /// <summary>In the lane.</summary>
    private protected void IsNowAborted() => _turn.IsAborted = true;

    internal sealed override bool HasStarted => _turn.HasStarted;

    /// <summary>Whether its handler has not given all of the body that it has told the length of.</summary>
    private protected bool IsShort => _turn.ToWrite > 0 && Verb != Verb.Head;

    internal static ClientGoneException Aborted() => new("The stream was reset.");

    /// <summary>What a handler has asked to read. He is not to go on where somebody else has read it for him, whatever comes of it.</summary>
    private protected ValueTask<ReadOnlyMemory<byte>> Out(ValueTask<ReadOnlyMemory<byte>> reading) => reading.IsCompletedSuccessfully && !Lane.KeepsHandlersOut ? reading : OutAsync(reading);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> OutAsync(ValueTask<ReadOnlyMemory<byte>> reading)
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

    /// <summary>In the lane: the whole response. The body is given, and what is left of it goes.</summary>
    private protected abstract void RespondHere(ReadOnlySpan<byte> contentType, Unsent body);

    /// <summary>The same with a body that is the caller's again as soon as this returns. If the response has not been said yet (<see cref="SaysAll"/>), that is for this to do.</summary>
    private protected abstract void RespondHere(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body, bool isSaid);

    /// <summary>In the lane: the head of a response whose body comes in pieces.</summary>
    private protected abstract void StartHere(ReadOnlySpan<byte> contentType, long length);

    /// <summary>In the lane, before a piece of so many bytes. False: there is no room for it, and the stream is over.</summary>
    private protected abstract bool TryBeginPiece(long length);

    /// <summary>In the lane: what waits to leave, for a piece to be put behind it.</summary>
    private protected abstract Unsent Waits { get; }

    /// <summary>In the lane, once it is there. Over once there is room for the next.</summary>
    private protected abstract ValueTask EndPiece();

    /// <summary>In the lane: something has failed that is nobody's doing but ours.</summary>
    private protected abstract void Break(Exception error);

    internal sealed override void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
            {
                if (!_turn.IsAborted)
                    RespondHere(contentType, body, isSaid: false);
            }

            return;
        }

        if (_turn.IsAborted)
            return;
        SaysAll(contentType, !body.IsEmpty);
        LateResponse.Leave(Lane, this, Turns, contentType, body);
    }

    private protected sealed override void RespondPieces(ReadOnlySpan<byte> contentType, Unsent body)
    {
        if (!_turn.IsAborted)
        {
            SaysAll(contentType, hasBody: true);
            if (Lane.TryEnter(out Lane.Turn turn))
            {
                using (turn)
                {
                    if (!_turn.IsAborted)
                        RespondHere(contentType, body);
                }
            }
            else
            {
                LateResponse.Leave(Lane, this, Turns, contentType, body);
            }
        }

        body.GiveUp();
    }

    /// <summary>The handler has said all of it: what it says from here on is refused, whether that has been written or not.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void SaysAll(ReadOnlySpan<byte> contentType, bool hasBody)
    {
        Check(contentType, hasBody, _turn.HasStarted);
        _turn.HasStarted = _turn.IsWhole = true;
    }

    /// <summary>It is done behind what was left before. The end of the request, and whatever else is of the stream, comes behind it.</summary>
    internal sealed override void RespondLate(ReadOnlySpan<byte> contentType, Unsent body)
    {
        try
        {
            if (_turn.IsAborted)
                return;
            if (body.IsOne && body.Length < WorthKeeping)
                RespondHere(contentType, body.Whole, isSaid: true);
            else
                RespondHere(contentType, body);
        }
        catch (Exception e)
        {
            Break(e);
        }
    }

    internal sealed override void Start(ReadOnlySpan<byte> contentType, long length)
    {
        Check(contentType, hasBody: false, _turn.HasStarted);
        if (HasNoBody)
            length = 0;
        (_turn.HasStarted, _turn.ToWrite) = (true, length);
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
            {
                if (!_turn.IsAborted)
                    StartHere(contentType, length);
            }
        }
        else
        {
            _ = StartLater(contentType.ToArray(), length);
        }
    }

    private async Task StartLater(byte[] contentType, long length)
    {
        using (await Lane.EnterAsync(new Claim(Turns)))
        {
            try
            {
                if (!_turn.IsAborted)
                    StartHere(contentType, length);
            }
            catch (Exception e)
            {
                Break(e);
            }
        }
    }

    internal sealed override ValueTask WriteAsync(BodyPiece piece)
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
            if (!_turn.IsAborted && TryBeginPiece(piece.Length))
            {
                piece.AddTo(Waits);
                return EndPiece();
            }
        }

        piece.GiveBack();
        throw Aborted();
    }

    private ValueTask WriteLater(BodyPiece piece)
    {
        Unsent copy = s_bodies.Take();
        piece.AddTo(copy); // of which nothing is kept once this returns
        return WriteLater(copy);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask WriteLater(Unsent piece)
    {
        try
        {
            ValueTask room;
            using (await Lane.EnterAsync(new Claim(Turns)))
            {
                if (_turn.IsAborted || !TryBeginPiece(piece.Length))
                    throw Aborted();
                piece.MoveTo(Waits);
                room = EndPiece();
            }

            await room.ConfigureAwait(false);
        }
        finally
        {
            piece.GiveUp();
            s_bodies.Give(piece);
            await Lane.OutAsync(); // whatever becomes of it: the handler goes on behind this
        }
    }

    // ---- Its handler, when that waits --------------------------------------------------------------------------

    private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _served;
    private Action? _goesOn;

    /// <summary>
    /// Its handler waits: the connection is told once it is done (<see cref="HandlerIsDone"/>). By what the stream has already, for each that waits would make objects otherwise; and with what was around the connection as it began
    /// around it, and not what the handler has put there: others are served there.
    /// </summary>
    public void Follow(ValueTask served)
    {
        _served = served.ConfigureAwait(false).GetAwaiter();
        if (_served.IsCompleted)
            GoOn(); // it has failed, or is done by now
        else
            _served.UnsafeOnCompleted(_goesOn ??= () => Watch.Run(static s => ((StreamExchange)s!).GoOn(), this));
    }

    private void GoOn()
    {
        ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter served = _served;
        _served = default; // the stream may serve another before this returns
        Exception? error = null;
        try
        {
            served.GetResult();
        }
        catch (Exception e)
        {
            error = e;
        }

        HandlerIsDone(error);
    }

    /// <summary>Its handler is done, or has failed so. What it has left is before this.</summary>
    private protected abstract void HandlerIsDone(Exception? error);

    // ---- As a WebSocket ---------------------------------------------------------------------------------------

    public bool IsSocket => _turn.Socket is not null;

    /// <summary>Whether a client that has been silent for so many seconds is asked now whether it is there.</summary>
    protected bool IsToBeAsked(int silent) => silent == _turn.ToAsk;

    /// <summary>Whether it was asked, and has not answered in time.</summary>
    protected bool IsGone(int silent) => silent - _turn.ToAsk >= _turn.ToAnswer;

    /// <summary>Whether the WebSocket waits for the rest of a message that is large already: unlike the next one, that has to come.</summary>
    public bool IsInsideMessage => _turn.IsInsideMessage;

    /// <summary>For the WebSocket: it waits for the rest of a large message, or no longer does.</summary>
    public virtual void WaitsForRestOfMessage(bool isWaited) => _turn.IsInsideMessage = isWaited;

    /// <summary>Whether the WebSocket is to end, for the server stops: its reads give nothing more.</summary>
    public bool IsToldToStop => _turn.IsToldToStop;

    /// <summary>The server stops. A request is answered; a WebSocket would last.</summary>
    public void TellStop()
    {
        if (_turn.Socket is null || IsToldToStop)
            return;
        _turn.IsToldToStop = true;
        WakeReader();
    }

    /// <summary>Whoever waits for more of the body goes on, and sees that it is told to stop.</summary>
    private protected abstract void WakeReader();

    internal override bool IsWebSocket => _turn.AsksForSocket;

    private protected override WebSocketLink Open(WebSocketAcceptContext context)
    {
        if (!IsWebSocket)
            throw RequestException.OfWebSocket(400, RequestException.NoWebSocket);
        if (TryGetHeader("sec-websocket-version"u8, out ReadOnlySpan<byte> version) && !version.SequenceEqual("13"u8))
            throw RequestException.OfWebSocket(400, RequestException.NoSuchWebSocket);

        int window = context.DangerousEnableCompression ? MessageDeflate.Negotiate(this) : 0;
        if (window != 0)
        {
            Span<byte> answer = stackalloc byte[MessageDeflate.MostAnswer];
            WriteField("sec-websocket-extensions"u8, answer[..MessageDeflate.WriteAnswer(answer, window)]);
        }

        (_turn.ToAsk, _turn.ToAnswer) = (context.SecondsToAsk, context.SecondsToAnswer);
        _turn.Socket = new StreamPipe(this);
        Status = 200;
        Start(default, -1);
        FlushAsync(); // the client waits for it before anything else: this waits for nobody
        IsLost = true;
        return _turn.Link = new WebSocketLink(_turn.Socket, _turn.Socket.Output, default, watch: null, stream: this, window, context);
    }
}
