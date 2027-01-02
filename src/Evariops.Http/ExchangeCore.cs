using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Json;
using Evariops.Http.Protocol;
using Evariops.Http.Routing;
using Evariops.Http.WebSockets;
using Evariops.IO.Rings.Network;

namespace Evariops.Http;

/// <summary>
/// A request and its response, as the server has them: the connection of HTTP/1.1, or a stream of HTTP/2 or HTTP/3. It serves one request after the other, and that is why no handler has it: what those are given is an
/// <see cref="Exchange"/>, that is of one request and of no other.
/// </summary>
internal abstract class ExchangeCore
{
    private protected Head Head = null!;

    /// <summary>
    /// What is of one request and of its response. An exchange serves one after the other, and the next may be somebody else's: all of this is made anew as it begins (<see cref="BeginTurn"/>), so that nothing has to be
    /// remembered to be cleared. A field that is of a request goes here, or in the like of it of each version, and nowhere else: <c>IsolationTests</c> looks at all of them.
    /// </summary>
    private struct Turn
    {
        public Asked Asked;
        public int RestAt; // in the head
        public Route? Route;
        public RouteValues Values;
        public long MostBody;
        public int Status;
        public bool? MayBeCompressed;
        public ReadOnlyMemory<byte> Lent; // of the body, by the last read
        public bool HasRead, HasWhole;
        public Departure Departure;
        public bool IsOfFiles;

        // For who watches over the server (Observer)
        public bool IsWatched, IsActive, IsWatchedAsHttps;
        public long BeganAt;
        public System.Diagnostics.Activity? Activity;
        public Hosting.RequestLog? Log;
    }

    /// <summary>What the head says by itself: the same bytes say it again (<see cref="KnownHeads"/>).</summary>
    internal struct Asked
    {
        public int Target, TargetLength, Path, PathLength, QueryLength, Authority, AuthorityLength; // in the head
        public bool HasWrongPath;
        public Verb Verb;
        public string? UnknownVerb;
    }

    private Turn _turn;

    /// <inheritdoc cref="Asked"/>
    private protected ref Asked WhatIsAsked => ref _turn.Asked;

    private protected ExchangeCore()
    {
        var exchange = new Exchange(this);
        (_request, _response) = (new HttpRequest(exchange), new HttpResponse(exchange));
    }

    /// <summary>Another request begins: there is nothing left of the one before. All of it is cleared where it is, which takes no longer than to clear some of it.</summary>
    private protected void BeginTurn()
    {
        _turn = default;
        _turn.MostBody = OfServer;
        _turn.Status = 200;
    }

    /// <summary>Which request it serves, of all those that it has: whoever has an <see cref="Exchange"/> of another has that of a request that is over.</summary>
    internal int Number { get; private set; }

    /// <summary>The handler of the request is done, or whoever was told of it: what they were given is of nothing any more, and whoever still waits for something of it is told so.</summary>
    internal virtual void EndTurn()
    {
        int number = ++Number;
        HttpRequest.Renumber(in _request, number);
        HttpResponse.Renumber(in _response, number);
        _transport.Unregister();
        _transport = default;
        _turn.Departure.Forget();
    }

    private HttpRequest _request;
    private HttpResponse _response;

    /// <summary>The request as its handler sees it. It is kept here for a value to be given to what it has, which C# lets nobody do to a structure that a property gives.</summary>
    internal ref readonly HttpRequest Request => ref _request;

    /// <summary>The same of the response.</summary>
    internal ref readonly HttpResponse Response => ref _response;

    internal ref bool IsWatched => ref _turn.IsWatched;
    internal ref bool IsActive => ref _turn.IsActive;
    internal ref bool IsWatchedAsHttps => ref _turn.IsWatchedAsHttps;
    internal ref long BeganAt => ref _turn.BeganAt;
    internal ref System.Diagnostics.Activity? Activity => ref _turn.Activity;
    internal ref Hosting.RequestLog? Log => ref _turn.Log;

    /// <summary>The connection that the request came by.</summary>
    internal abstract Hosting.ConnectionWatch Watch { get; }

    /// <inheritdoc cref="Exchange.Client"/>
    internal IPEndPoint? Client
    {
        get
        {
            if (Watch.Client is not { } peer)
                return null;
            if (peer.Address.IsIPv4MappedToIPv6)
                peer = new IPEndPoint(Hosting.TrustedProxies.Plain(peer.Address), peer.Port);
            return Watch.Proxies is { } proxies && Head is not null ? proxies.ClientOf(this, peer, out _) : peer;
        }
    }

    /// <inheritdoc cref="Exchange.IsHttps"/>
    internal bool IsHttps => (Watch.Proxies is { } proxies && Head is not null && Watch.Client is { } peer ? proxies.IsHttps(this, peer) : null) ?? Watch.IsTls;

    private CancellationTokenRegistration _transport; // which tells of it, over some versions

    /// <inheritdoc cref="Exchange.ClientLeft"/>
    internal CancellationToken ClientLeft
    {
        get
        {
            Departure.Source source = _turn.Departure.Take(Watch, out bool isNew);
            if (isNew)
                _transport = Leaving.UnsafeRegister(static s => ((Departure.Source)s!).Tell(), source);
            return source.Token;
        }
    }

    /// <summary>What is cancelled when the transport of the request finds that the client has left, unless the request is told of it by <see cref="TellLeft"/>.</summary>
    private protected virtual CancellationToken Leaving => default;

    private protected void TellLeft() => _turn.Departure.Tell();

    /// <summary>
    /// Whether the request is for files, and no other handler has anything to do with it: nothing was written for it since it came, and what was found out of the disk after that holds (<see cref="CameBefore"/>).
    /// </summary>
    internal bool IsOfFiles => _turn.IsOfFiles;

    /// <summary>A handler that serves files is asked for some: by the router, or by another handler, that may have written them just now.</summary>
    internal void IsServedBy(Handler files) => _turn.IsOfFiles = ReferenceEquals(_turn.Route?.Handler, files);

    /// <summary>A moment by which the request had come, and all that its client asked for before it was done (<see cref="Hosting.ConnectionWatch.CameBefore"/>).</summary>
    internal virtual long CameBefore => Watch.CameBefore;

    /// <summary>Why a handler has ended: one that stops since its client has left has not failed.</summary>
    internal Exception CauseOf(Exception error) =>
        error is OperationCanceledException && ClientLeft.IsCancellationRequested ? new ClientGoneException("The handler stopped, for its client has left.", error) : error;

    /// <inheritdoc cref="Exchange.Version"/>
    internal abstract Version Version { get; }

    // ---- The request, as the server has it ------------------------------------------------------------------

    /// <inheritdoc cref="HttpRequest.Verb"/>
    internal Verb Verb
    {
        get => _turn.Asked.Verb;
        private protected set => _turn.Asked.Verb = value;
    }

    /// <summary>The method of a request whose <see cref="Verb"/> is <see cref="Verb.Other"/>.</summary>
    internal string? UnknownVerb => _turn.Asked.UnknownVerb;

    private protected void SetVerb(ReadOnlySpan<byte> method)
    {
        Verb = Verbs.Parse(method);
        _turn.Asked.UnknownVerb = Verb == Verb.Other ? Encoding.ASCII.GetString(method) : null;
    }

    /// <inheritdoc cref="HttpRequest.Path"/>
    internal ReadOnlySpan<byte> Path => Head.Bytes.AsSpan(_turn.Asked.Path, _turn.Asked.PathLength);

    /// <inheritdoc cref="HttpRequest.Target"/>
    internal ReadOnlySpan<byte> Target => Head.Bytes.AsSpan(_turn.Asked.Target, _turn.Asked.TargetLength);

    /// <inheritdoc cref="HttpRequest.Query"/>
    internal ReadOnlySpan<byte> Query => _turn.Asked.QueryLength == 0 ? default : Head.Bytes.AsSpan(_turn.Asked.Target + _turn.Asked.TargetLength - _turn.Asked.QueryLength, _turn.Asked.QueryLength);

    /// <inheritdoc cref="HttpRequest.Authority"/>
    internal ReadOnlySpan<byte> Authority => _turn.Asked.AuthorityLength > 0 ? Head.Bytes.AsSpan(_turn.Asked.Authority, _turn.Asked.AuthorityLength) : TryGetHeader("host"u8, out ReadOnlySpan<byte> host) ? host : default;

    private protected void SetAuthority(int at, int length)
    {
        _turn.Asked.Authority = at;
        _turn.Asked.AuthorityLength = length;
    }

    /// <inheritdoc cref="HttpRequest.Rest"/>
    internal ReadOnlySpan<byte> Rest => Path[RestAt..];

    internal ref int RestAt => ref _turn.RestAt;

    /// <summary>What serves the request, once it was found: if it has parameters, or if somebody watches over the server.</summary>
    internal ref Route? Route => ref _turn.Route;

    internal ref RouteValues Values => ref _turn.Values;

    /// <summary>Whether an escape of the path is not whole: it is as it was sent, and is that of nothing.</summary>
    internal bool HasWrongPath => _turn.Asked.HasWrongPath;

    /// <summary>Whether the path is not written as it was sent, for it had another form.</summary>
    internal bool HasOtherPath => _turn.Asked.Path != _turn.Asked.Target;

    /// <summary>The same as <see cref="SetTarget"/> for a target whose path is in its normal form, and ends where it is told.</summary>
    private protected void SetNormalTarget(int at, int length, int path)
    {
        ref Asked asked = ref _turn.Asked;
        (asked.Target, asked.TargetLength, asked.Path, asked.PathLength) = (at, length, at, path);
        asked.QueryLength = Math.Max(length - path - 1, 0);
    }

    private protected void SetTarget(int at, int length)
    {
        ReadOnlySpan<byte> target = Head.Bytes.AsSpan(at, length);
        int question = target.IndexOf((byte)'?');
        (_turn.Asked.Target, _turn.Asked.TargetLength) = (at, length);
        _turn.Asked.Path = at;
        _turn.Asked.PathLength = question < 0 ? length : question;
        _turn.Asked.QueryLength = question < 0 ? 0 : length - question - 1;
        _turn.Asked.HasWrongPath = false;
        if (UriText.MayNotBeNormal(target[.._turn.Asked.PathLength]))
            NormalizePath();
    }

    /// <summary>The path in its normal form, behind the head: what was sent stays as it is.</summary>
    private void NormalizePath()
    {
        Head head = Head;
        if (_turn.Asked.PathLength > Watch.Limits.MaxRequestLineSize)
            return; // it is refused for that
        int at = head.Used;
        head.Ensure(at + _turn.Asked.PathLength);
        _turn.Asked.HasWrongPath = !UriText.TryNormalize(Path, head.Bytes.AsSpan(at, _turn.Asked.PathLength), out int length);
        if (HasWrongPath)
            return;
        head.Used = at + length;
        (_turn.Asked.Path, _turn.Asked.PathLength) = (at, length);
    }

    /// <inheritdoc cref="HttpRequest.TryGetParameter(ReadOnlySpan{byte}, out ReadOnlySpan{byte})"/>
    internal bool TryGetParameter(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (Route is not { } route)
            return false;
        for (int i = 0; i < route.Parameters.Length; i++)
        {
            if (!name.SequenceEqual(route.Parameters[i]))
                continue;
            value = Path.Slice((int)(Values[i] >> 16), (int)(Values[i] & 0xffff));
            if (HasOtherPath && value.Contains((byte)'%')) // one that has escapes was put in its normal form
                value = Unescape(value);
            return true;
        }

        return false;
    }

    /// <summary>The value of the query that has this name, as it was sent. One that is there twice is refused: whoever took one of them would choose for the client, and not as others on the way have.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryFindInQuery(scoped ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        ReadOnlySpan<byte> query = Query;
        if (!QueryValues.TryNext(ref query, name, out value))
            return false;
        if (!query.IsEmpty && QueryValues.TryNext(ref query, name, out _))
            RequestException.ThrowRepeated(name);
        return true;
    }

    private static ReadOnlySpan<byte> Unescape(ReadOnlySpan<byte> text)
    {
        var into = new byte[text.Length];
        return UriText.TryUnescape(text, into, out int length) ? into.AsSpan(0, length) : default;
    }

    /// <summary>All of its fields, for who looks for several.</summary>
    internal Head Fields => Head;

    /// <inheritdoc cref="HttpRequest.HeaderCount"/>
    internal int HeaderCount => Head.Count;

    /// <inheritdoc cref="HttpRequest.GetHeader"/>
    internal void GetHeader(int index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = Head.NameOf(Head.Fields[index]);
        value = Head.ValueAt(index);
    }

    /// <inheritdoc cref="HttpRequest.TryGetHeader"/>
    internal bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => Head.TryGet(name, out value);

    /// <inheritdoc cref="HttpRequest.ContentLength"/>
    internal abstract long? ContentLength { get; }

    private const long OfServer = -1;

    /// <inheritdoc cref="HttpRequest.MaxRequestBodySize"/>
    internal long? MaxRequestBodySize
    {
        get => _turn.MostBody == OfServer ? Watch.Limits.MaxRequestBodySize : _turn.MostBody == long.MaxValue ? null : _turn.MostBody;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value ?? 0, nameof(value));
            _turn.MostBody = value ?? long.MaxValue;
        }
    }

    /// <summary>The same, where no bound is a number too.</summary>
    internal long MostOfBody => _turn.MostBody == OfServer ? Watch.Limits.MaxRequestBodySize ?? long.MaxValue : _turn.MostBody;

    /// <summary>The whole body, in one piece of the server's own memory, that is there until the request is over. For the server alone: a handler gets it by <see cref="Body"/>.</summary>
    internal abstract ValueTask<ReadOnlyMemory<byte>> ReadWholeAsync(int most);

    /// <summary>The same of what has come since the last call, until the next one. Empty: the body is over.</summary>
    internal abstract ValueTask<ReadOnlyMemory<byte>> ReadAsync();

    /// <inheritdoc cref="HttpRequest.ReadWholeAsync(int)"/>
    internal ValueTask LendWholeAsync(int most)
    {
        if (_turn.HasWhole)
        {
            if (_turn.Lent.Length > most)
                RequestException.ThrowTooLarge(most);
            return default; // it is there already, as after a handler was given what it says in JSON
        }

        ValueTask<ReadOnlyMemory<byte>> reading = ReadWholeAsync(most);
        if (!reading.IsCompletedSuccessfully)
            return WaitAsync(reading);
        Lend(reading.Result);
        _turn.HasWhole = true;
        return default;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        async ValueTask WaitAsync(ValueTask<ReadOnlyMemory<byte>> reading)
        {
            _isReading = 1;
            try
            {
                Lend(await reading.ConfigureAwait(false));
                _turn.HasWhole = true;
            }
            finally
            {
                EndRead();
            }
        }
    }

    /// <inheritdoc cref="HttpRequest.ReadAsync"/>
    internal ValueTask<bool> LendNextAsync()
    {
        (_turn.Lent, _turn.HasWhole) = (default, false);
        ValueTask<ReadOnlyMemory<byte>> reading = ReadAsync();
        return reading.IsCompletedSuccessfully ? new(Lend(reading.Result)) : WaitAsync(reading);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<bool> WaitAsync(ValueTask<ReadOnlyMemory<byte>> reading)
        {
            _isReading = 1;
            try
            {
                return Lend(await reading.ConfigureAwait(false));
            }
            finally
            {
                EndRead();
            }
        }
    }

    // A read that its handler does not wait for, and that goes on once it is done. These are of the exchange, and not of one request: that is what they are looked at for
    private int _isReading;
    private TaskCompletionSource? _readOver;

    /// <summary>Whether a handler waits for more of the body, or somebody still does though the handler is done.</summary>
    private protected bool IsReading => Volatile.Read(ref _isReading) != 0;

    /// <summary>Over once nobody does.</summary>
    private protected async Task ReadOverAsync()
    {
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _readOver, over); // before the read is looked at again: one side sees the other
        if (IsReading)
            await over.Task.ConfigureAwait(false);
        _readOver = null;
    }

    private void EndRead()
    {
        Interlocked.Exchange(ref _isReading, 0);
        Volatile.Read(ref _readOver)?.TrySetResult();
    }

    private bool Lend(ReadOnlyMemory<byte> bytes)
    {
        (_turn.Lent, _turn.HasRead) = (bytes, true);
        return !bytes.IsEmpty;
    }

    /// <inheritdoc cref="HttpRequest.Body"/>
    internal ReadOnlySpan<byte> Body => _turn.HasRead || ContentLength == 0 ? _turn.Lent.Span
        : throw new InvalidOperationException("The body was not read: 'await exchange.Request.ReadWholeAsync()' waits for all of it, and 'ReadAsync()' for the next piece.");

    // ---- The response, as the server has it -----------------------------------------------------------------

    /// <inheritdoc cref="HttpResponse.Status"/>
    internal ref int Status => ref _turn.Status;

    /// <inheritdoc cref="HttpResponse.MayBeCompressed"/>
    internal bool MayBeCompressed
    {
        get => _turn.MayBeCompressed ?? Watch.CompressesResponses;
        set => _turn.MayBeCompressed = value;
    }

    /// <summary>One more field, of a part of the server that has made sure of it already (<see cref="HttpResponse.AddHeader(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>).</summary>
    internal void AddKnown(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => WriteField(name, value);

    /// <summary>Before the head of each response: the first of a connection tells where HTTP/3 is, and a client remembers it for a day.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void Announce(Hosting.ConnectionWatch watch)
    {
        if (watch.Announces is not { } where)
            return;
        watch.Announces = null;
        WriteField("alt-svc"u8, where);
    }

    /// <summary>One more field, that is known to be right.</summary>
    private protected abstract void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value);

    /// <summary>One more behind the body, that is known to be right too.</summary>
    internal abstract void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value);

    /// <summary>The status of a response that its handler did not give: the one that it said, or else that there is nothing to say. Its fields go with it.</summary>
    private protected int StatusOfNothing => Status == 200 ? 204 : Status is > 200 and <= 999 ? Status : 500;

    /// <summary>Whether a response of this status has no body, whatever it is asked for (RFC 9110, 6.4.1).</summary>
    private protected bool HasNoBody => Status is 204 or 205 or 304;

    /// <summary>What a handler says of its response, before a byte of it is written. A second one would be taken for that of the next request.</summary>
    private protected void Check(ReadOnlySpan<byte> contentType, bool hasBody, bool hasStarted)
    {
        if (hasStarted)
            throw new InvalidOperationException("The request has its response already.");
        if (Status != 200)
            CheckStatus(hasBody);
        if (!Grammar.IsWholeValue(contentType))
            throw new ArgumentException("This is no type of a response.");
    }

    /// <summary>A piece of a response goes between its head and its end.</summary>
    private protected static void CheckPiece(bool isInPlace)
    {
        if (!isInPlace)
            throw new InvalidOperationException("The response has not started, or is whole already.");
    }

    /// <summary>Whether a response ends with this status: one below says that another comes.</summary>
    internal static bool IsStatus(int status) => status is >= 200 and <= 999;

    private void CheckStatus(bool hasBody)
    {
        if (!IsStatus(Status))
            throw new InvalidOperationException($"{Status} is no status that a response ends with.");
        if (hasBody && HasNoBody)
            throw new InvalidOperationException($"A response of status {Status} has no body.");
    }

    /// <inheritdoc cref="HttpResponse.HasStarted"/>
    internal abstract bool HasStarted { get; }

    /// <inheritdoc cref="HttpResponse.Start"/>
    internal abstract void Start(ReadOnlySpan<byte> contentType, long length);

    /// <summary>A piece of the body, of which nothing is kept once this returns: it is copied by then. Over once the connection has room for the next.</summary>
    internal abstract ValueTask WriteAsync(BodyPiece piece);

    /// <summary>Whether a file goes to the client as it is on the disk, so that nobody has to read it (<see cref="WriteFileAsync"/>): nothing encrypts it, nor cuts it in frames.</summary>
    [SupportedOSPlatformGuard("linux")]
    internal virtual bool TakesFiles => false;

    /// <summary>
    /// The next piece of a file, for a response that was started with the length of all that is sent of it. Over once the connection has room for the next. Tells the length of the piece: 0 when the file is
    /// shorter than it was.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal virtual ValueTask<int> WriteFileAsync(RingFileSource file, long offset, long count) => throw new NotSupportedException();

    /// <inheritdoc cref="HttpResponse.FlushAsync"/>
    internal abstract ValueTask FlushAsync();

    /// <summary>The response of a handler that has ended without one: what it said, or why it did not. The client is told what it can do something about.</summary>
    private protected void RespondTo(Exception? error)
    {
        if (error is RequestException { Detail: { } detail } refused)
        {
            if (refused.Status == 415)
                WriteField("accept"u8, JsonBodies.ContentType); // the one type that we ask for ourselves (RFC 9110, 15.5.16)
            if (refused.IsOfWebSocket)
                WriteField("sec-websocket-version"u8, "13"u8); // RFC 6455, 4.4
            if (refused.Status == 426) // RFC 9110, 15.5.22
            {
                WriteField("upgrade"u8, "websocket"u8);
                WriteField("connection"u8, "upgrade"u8);
            }

            Problem(refused.Status, detail);
            return;
        }

        Status = error switch
        {
            null => StatusOfNothing,
            RequestException e => e.Status,
            _ => 500,
        };
        Respond(default, default(ReadOnlySpan<byte>));
    }

    internal void CheckNotStarted()
    {
        if (HasStarted)
            throw new InvalidOperationException("The request has its response already.");
    }

    /// <summary>Where what was made is, or where to go (RFC 9110, 10.2.2).</summary>
    [SkipLocalsInit]
    internal void AddLocation(string location)
    {
        const int OnStack = 512;
        byte[]? rented = null;
        Span<byte> into = location.Length <= OnStack / UriText.MostPerChar ? stackalloc byte[OnStack] : rented = Arrays.Shared.Rent(location.Length * UriText.MostPerChar);
        WriteField("location"u8, into[..UriText.WriteReference(location, into)]);
        if (rented is not null)
            Arrays.Shared.Return(rented);
    }

    // ---- A response that is there whole ---------------------------------------------------------------------

    /// <summary>The whole response.</summary>
    internal abstract void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body);

    /// <summary>
    /// The same, from memory that nobody changes any more: it may be read after this returns. With an array, that it lies in and that is of the pool, that is given away: it goes back there once it has left.
    /// </summary>
    internal void RespondWith(ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body, byte[]? array = null)
    {
        if (body.Length < WorthKeeping || Verb == Verb.Head)
        {
            Respond(contentType, body.Span);
            Unsent.GiveBack(array);
            return;
        }

        Unsent pieces = s_bodies.Take();
        pieces.Show(body, array);
        RespondPieces(contentType, pieces);
        s_bodies.Give(pieces);
    }

    /// <summary>What a body is written to that is made here (<see cref="RespondWith(ReadOnlySpan{byte}, Unsent)"/>): whoever takes one gives it back, empty.</summary>
    internal static readonly Spare<Unsent> s_bodies = new(static () => new Unsent(), most: 4);

    /// <summary>The same, from what was written there: it is taken, with its arrays, and nothing is there any more.</summary>
    internal void RespondWith(ReadOnlySpan<byte> contentType, Unsent body)
    {
        if (body.IsOne && (body.Length < WorthKeeping || Verb == Verb.Head))
        {
            Respond(contentType, body.Whole);
            body.Clear();
            return;
        }

        RespondPieces(contentType, body);
    }

    /// <summary>From how many bytes on a body leaves from where it is. Fewer are copied.</summary>
    internal abstract int WorthKeeping { get; }

    /// <summary>The whole response, from pieces: they are taken from there.</summary>
    private protected abstract void RespondPieces(ReadOnlySpan<byte> contentType, Unsent body);

    /// <summary>In the lane: a whole response that was said while somebody else was there, and was found right then (<see cref="LateResponse"/>). What is taken of the body is no more in there. Nobody hears of what is thrown here.</summary>
    internal abstract void RespondLate(ReadOnlySpan<byte> contentType, Unsent body);

    /// <summary>A response without a body.</summary>
    internal void Respond(int status)
    {
        Status = status;
        Respond(default, default(ReadOnlySpan<byte>));
    }

    /// <inheritdoc cref="HttpResponse.Problem"/>
    [MethodImpl(MethodImplOptions.NoInlining)] // a handler that refuses what it is given has this in its way: it is not to be slower for those that it serves
    internal void Problem(int status, string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        Reply.CheckError(status);
        CheckNotStarted();
        Status = status;
        JsonBodies.Respond(this, ProblemDetails.Of(status, detail));
    }

    // ---- As a WebSocket ---------------------------------------------------------------------------------------

    /// <inheritdoc cref="HttpRequest.IsWebSocket"/>
    internal abstract bool IsWebSocket { get; }

    /// <summary>Opens the one that the client asks for, or throws what it is told.</summary>
    private protected abstract WebSocketLink Open(WebSocketAcceptContext context);

    /// <inheritdoc cref="Exchange.AcceptWebSocket"/>
    internal WebSocketLink AcceptWebSocket(WebSocketAcceptContext? context)
    {
        CheckNotStarted();
        WebSocketLink link = Open(context ?? WebSocketAcceptContext.Default);
        HttpRequest.Renumber(in _request, Exchange.OfSocket); // over HTTP/1.1 its memory is given back already: it is to be read no more over any version
        return link;
    }
}
