using Evariops.Http.WebSockets;

namespace Evariops.Http.Protocol;

/// <summary>
/// A request that is a stream among others, as HTTP/2 and HTTP/3 have them: what is a head of one, how its pieces make those of HTTP/1.1, and the
/// WebSocket that it may become. How its bytes come and go is of each version.
/// </summary>
internal abstract class StreamExchange : Exchange, IFieldSink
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

    private Seen _seen;
    private bool _malformed, _isTrailer;
    private bool _asksForSocket; // an extended CONNECT (RFC 8441, RFC 9220)
    private StreamPipe? _socket; // that was accepted
    private WebSocketLink? _link;
    private int _mostListSize, _listSize, _path, _pathSize, _cookies;
    private long _length;        // of the body, -1: not told

    /// <summary>The client has ended its side, and all that it sent has come.</summary>
    public bool RemoteEnded;

    public bool TooLarge { get; private set; }

    /// <summary>The head is larger than is read: what it asks is not known.</summary>
    protected void GiveHeadUp() => TooLarge = true;

    /// <summary>The length that the client gave to the body, or -1.</summary>
    protected long Length => _length;

    protected void BeginHead(bool isEnded)
    {
        RemoteEnded = isEnded;
        Head = Head.Rent();
        ResetRequest();
        Verb = Verb.Other;
        _seen = 0;
        _malformed = _isTrailer = TooLarge = _asksForSocket = IsToldToStop = IsInsideMessage = false;
        _listSize = _cookies = 0;
        _mostListSize = Watch.Limits.MaxRequestHeadersTotalSize;
        _length = -1;
    }

    protected void ReleaseHead()
    {
        Head?.Return();
        Head = null!;
        _link?.Dispose(); // if whoever served it did not
        _link = null;
        _socket?.Release();
        _socket = null;
    }

    /// <summary>What ends the connection of a client that sends headers without end.</summary>
    private protected abstract Exception TooMuch();

    Head IFieldSink.Head => Head;

    public void ExpectTrailers()
    {
        _isTrailer = true;
        _listSize = 0;
    }

    /// <summary>For whoever comes to the end of the body: what is behind it is not whole when there was too much of it.</summary>
    protected void CheckTrailers()
    {
        if (_isTrailer && TooLarge)
            RequestException.Throw(431, "The trailers are too large.");
    }

    public bool Counts(int length)
    {
        if ((_listSize += length + 32) <= _mostListSize)
            return true;
        TooLarge = true;
        return _listSize <= _mostListSize * 4 ? false : throw TooMuch();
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
                if (Head.TrailerCount >= Head.MostFields)
                    TooLarge = true;
                else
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
                SetVerb(text);
                _malformed |= !Grammar.IsToken(text);
                break;
            case FieldKind.Path:
                Once(Seen.Path);
                _path = value;
                _pathSize = valueLength;
                break;
            case FieldKind.Scheme:
                Once(Seen.Scheme);
                _malformed |= !Grammar.IsScheme(text);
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
        else if (Verb == Verb.Connect)
        {
            return false; // one of a tunnel says no path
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

    public bool IsTargetTooLong => _pathSize > Watch.Limits.MaxRequestLineSize;

    /// <summary>Whether the client waits to be told before it sends its body.</summary>
    protected bool AsksWhetherToSend => TryGetHeader("expect"u8, out ReadOnlySpan<byte> expected) && System.Text.Ascii.EqualsIgnoreCase(expected, "100-continue"u8);

    /// <summary>To a CONNECT, any 2xx says that it is open: a page that knows nothing of WebSockets does not say that.</summary>
    protected int StatusToTell => _asksForSocket && _socket is null && Status < 300 ? 400 : Status;

    // ---- As a WebSocket ---------------------------------------------------------------------------------------

    public bool IsSocket => _socket is not null;

    private int _toAsk, _toAnswer; // seconds

    /// <summary>Whether a client that has been silent for so many seconds is asked now whether it is there.</summary>
    protected bool IsToBeAsked(int silent) => silent == _toAsk;

    /// <summary>Whether it was asked, and has not answered in time.</summary>
    protected bool IsGone(int silent) => silent - _toAsk >= _toAnswer;

    /// <summary>Whether the WebSocket waits for the rest of a message that is large already: unlike the next one, that has to come.</summary>
    public bool IsInsideMessage { get; private set; }

    /// <summary>For the WebSocket: it waits for the rest of a large message, or no longer does.</summary>
    public virtual void WaitsForRestOfMessage(bool isWaited) => IsInsideMessage = isWaited;

    /// <summary>Whether the WebSocket is to end, for the server stops: its reads give nothing more.</summary>
    public bool IsToldToStop { get; private set; }

    /// <summary>The server stops. A request is answered; a WebSocket would last.</summary>
    public void TellStop()
    {
        if (_socket is null || IsToldToStop)
            return;
        IsToldToStop = true;
        WakeReader();
    }

    /// <summary>Whoever waits for more of the body goes on, and sees that it is told to stop.</summary>
    private protected abstract void WakeReader();

    public override WebSocketLink? AcceptWebSocket(WebSocketAcceptContext? context = null)
    {
        context ??= WebSocketAcceptContext.Default;
        if (!_asksForSocket || HasStarted)
            return null;
        if (TryGetHeader("sec-websocket-version"u8, out ReadOnlySpan<byte> version) && !version.SequenceEqual("13"u8))
        {
            WriteField("sec-websocket-version"u8, "13"u8);
            Respond(400);
            return null;
        }

        int window = context.DangerousEnableCompression ? MessageDeflate.Negotiate(this) : 0;
        if (window != 0)
        {
            Span<byte> answer = stackalloc byte[MessageDeflate.MostAnswer];
            WriteField("sec-websocket-extensions"u8, answer[..MessageDeflate.WriteAnswer(answer, window)]);
        }

        (_toAsk, _toAnswer) = (context.SecondsToAsk, context.SecondsToAnswer);
        _socket = new StreamPipe(this);
        Status = 200;
        Start(default, -1);
        FlushAsync(); // the client waits for it before anything else: this waits for nobody
        return _link = new WebSocketLink(_socket, _socket.Output, default, watch: null, stream: this, window, context);
    }
}
