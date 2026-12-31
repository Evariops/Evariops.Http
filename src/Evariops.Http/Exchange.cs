using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Http.Compression;
using Evariops.Http.Files;
using Evariops.Http.Json;
using Evariops.Http.Protocol;
using Evariops.Http.Routing;
using Evariops.Http.WebSockets;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http;

/// <summary>
/// A request and its response, the same to a handler whatever the version of HTTP. It is the handler's until what it returned has ended. What is read of the client is its <see cref="Request"/>, and what it is sent
/// beside its body is its <see cref="Response"/>; a response that is there whole is given here.
/// </summary>
public abstract class Exchange
{
    private protected Head Head = null!;

    /// <summary>
    /// What is of one request and of its response. An exchange serves one after the other, and the next may be somebody else's: all of this is made anew as it begins (<see cref="BeginTurn"/>), so that nothing has to be
    /// remembered to be cleared. A field that is of a request goes here, or in the like of it of each version, and nowhere else: <c>IsolationTests</c> looks at all of them.
    /// </summary>
    private struct Turn
    {
        public int Target, TargetLength, Path, PathLength, QueryLength, Authority, AuthorityLength, RestAt; // in the head
        public bool HasWrongPath;
        public Verb Verb;
        public string? UnknownVerb;
        public Route? Route;
        public RouteValues Values;
        public long MostBody;
        public int Status;
        public bool? MayBeCompressed;

        // For who watches over the server (Observer)
        public bool IsWatched, IsActive, IsWatchedAsHttps;
        public long BeganAt;
        public System.Diagnostics.Activity? Activity;
        public Hosting.RequestLog? Log;
    }

    private Turn _turn;

    /// <summary>Another request begins: there is nothing left of the one before. All of it is cleared where it is, which takes no longer than to clear some of it.</summary>
    private protected void BeginTurn()
    {
        _turn = default;
        _turn.MostBody = OfServer;
        _turn.Status = 200;
    }

    private protected Exchange()
    {
        Request = new HttpRequest(this);
        Response = new HttpResponse(this);
    }

    /// <summary>What the client asks.</summary>
    public HttpRequest Request { get; }

    /// <summary>What it gets: the status, the fields, and a body that is written piece by piece.</summary>
    public HttpResponse Response { get; }

    internal ref bool IsWatched => ref _turn.IsWatched;
    internal ref bool IsActive => ref _turn.IsActive;
    internal ref bool IsWatchedAsHttps => ref _turn.IsWatchedAsHttps;
    internal ref long BeganAt => ref _turn.BeganAt;
    internal ref System.Diagnostics.Activity? Activity => ref _turn.Activity;
    internal ref Hosting.RequestLog? Log => ref _turn.Log;

    /// <summary>The connection that the request came by.</summary>
    internal abstract Hosting.ConnectionWatch Watch { get; }

    /// <summary>
    /// Where the client is, or null: it has left already, or the host does not say. Behind a proxy that the server was told to trust (<see cref="HttpServerOptions.TrustedProxies"/>), whom that one says that the
    /// request is of, with port 0 when it does not say it; and otherwise the proxy itself.
    /// </summary>
    public IPEndPoint? Client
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

    /// <summary>
    /// Whether the client asked over TLS: that of the server, or that of a proxy that the server was told to trust (<see cref="HttpServerOptions.TrustedProxies"/>), which says so by <c>X-Forwarded-Proto</c>, or as the
    /// connection began (<see cref="HttpServer.ListenProxyProtocol(string, Tls.TlsCertificate[])"/>). It is what a URL of the application begins with, for its clients: <c>https</c> or <c>http</c>.
    /// </summary>
    public bool IsHttps => (Watch.Proxies is { } proxies && Head is not null && Watch.Client is { } peer ? proxies.IsHttps(this, peer) : null) ?? Watch.IsTls;

    private Departure _departure;
    private CancellationTokenRegistration _transport; // which tells of it, over some versions

    /// <summary>
    /// Cancelled once nobody waits for the response any more, while a handler still makes it: the client has given the request up or left, or it was cut for being too slow. A handler gives it to what it waits for, and
    /// one that ends by an <see cref="OperationCanceledException"/> because of it has not failed. One that goes on does no harm.
    /// </summary>
    /// <remarks>
    /// Over HTTP/1.1, a client that ends its side is taken to have left, for that is all that is seen of one that does: a response is sent all the same, since it may have said only that it has no other request. One that
    /// leaves with more than 64 KB of its body behind it that nobody has read is not seen until they are. What is registered here is to be disposed with the handler.
    /// </remarks>
    public CancellationToken ClientLeft
    {
        get
        {
            Departure.Source source = _departure.Take(Watch, out bool isNew);
            if (isNew)
                _transport = Leaving.UnsafeRegister(static s => ((Departure.Source)s!).Tell(), source);
            return source.Token;
        }
    }

    /// <summary>What is cancelled when the transport of the request finds that the client has left, unless the request is told of it by <see cref="TellLeft"/>.</summary>
    private protected virtual CancellationToken Leaving => default;

    private protected void TellLeft() => _departure.Tell();

    /// <summary>The handler is done.</summary>
    internal void ForgetClient()
    {
        _transport.Unregister();
        _transport = default;
        _departure.Forget();
    }

    /// <summary>Why a handler has ended: one that stops since its client has left has not failed.</summary>
    internal Exception CauseOf(Exception error) =>
        error is OperationCanceledException && ClientLeft.IsCancellationRequested ? new ClientGoneException("The handler stopped, for its client has left.", error) : error;

    /// <summary>The version of HTTP that it speaks (<see cref="HttpVersion"/>).</summary>
    public abstract Version Version { get; }

    // ---- The request, as the server has it ------------------------------------------------------------------

    /// <inheritdoc cref="HttpRequest.Verb"/>
    internal Verb Verb
    {
        get => _turn.Verb;
        private protected set => _turn.Verb = value;
    }

    /// <summary>The method of a request whose <see cref="Verb"/> is <see cref="Verb.Other"/>.</summary>
    internal string? UnknownVerb => _turn.UnknownVerb;

    private protected void SetVerb(ReadOnlySpan<byte> method)
    {
        Verb = Verbs.Parse(method);
        _turn.UnknownVerb = Verb == Verb.Other ? Encoding.ASCII.GetString(method) : null;
    }

    /// <inheritdoc cref="HttpRequest.Path"/>
    internal ReadOnlySpan<byte> Path => Head.Bytes.AsSpan(_turn.Path, _turn.PathLength);

    /// <inheritdoc cref="HttpRequest.Target"/>
    internal ReadOnlySpan<byte> Target => Head.Bytes.AsSpan(_turn.Target, _turn.TargetLength);

    /// <inheritdoc cref="HttpRequest.Query"/>
    internal ReadOnlySpan<byte> Query => _turn.QueryLength == 0 ? default : Head.Bytes.AsSpan(_turn.Target + _turn.TargetLength - _turn.QueryLength, _turn.QueryLength);

    /// <inheritdoc cref="HttpRequest.Authority"/>
    internal ReadOnlySpan<byte> Authority => _turn.AuthorityLength > 0 ? Head.Bytes.AsSpan(_turn.Authority, _turn.AuthorityLength) : TryGetHeader("host"u8, out ReadOnlySpan<byte> host) ? host : default;

    private protected void SetAuthority(int at, int length)
    {
        _turn.Authority = at;
        _turn.AuthorityLength = length;
    }

    /// <inheritdoc cref="HttpRequest.Rest"/>
    internal ReadOnlySpan<byte> Rest => Path[RestAt..];

    internal ref int RestAt => ref _turn.RestAt;

    /// <summary>What serves the request, once it was found: if it has parameters, or if somebody watches over the server.</summary>
    internal ref Route? Route => ref _turn.Route;

    internal ref RouteValues Values => ref _turn.Values;

    /// <summary>Whether an escape of the path is not whole: it is as it was sent, and is that of nothing.</summary>
    internal bool HasWrongPath => _turn.HasWrongPath;

    /// <summary>Whether the path is not written as it was sent, for it had another form.</summary>
    internal bool HasOtherPath => _turn.Path != _turn.Target;

    private protected void SetTarget(int at, int length)
    {
        ReadOnlySpan<byte> target = Head.Bytes.AsSpan(at, length);
        int question = target.IndexOf((byte)'?');
        (_turn.Target, _turn.TargetLength) = (at, length);
        _turn.Path = at;
        _turn.PathLength = question < 0 ? length : question;
        _turn.QueryLength = question < 0 ? 0 : length - question - 1;
        _turn.HasWrongPath = false;
        if (UriText.MayNotBeNormal(target[.._turn.PathLength]))
            NormalizePath();
    }

    /// <summary>The path in its normal form, behind the head: what was sent stays as it is.</summary>
    private void NormalizePath()
    {
        Head head = Head;
        if (_turn.PathLength > Watch.Limits.MaxRequestLineSize)
            return; // it is refused for that
        int at = head.Used;
        head.Ensure(at + _turn.PathLength);
        _turn.HasWrongPath = !UriText.TryNormalize(Path, head.Bytes.AsSpan(at, _turn.PathLength), out int length);
        if (HasWrongPath)
            return;
        head.Used = at + length;
        (_turn.Path, _turn.PathLength) = (at, length);
    }

    /// <summary>All of its fields, for who looks for several.</summary>
    internal Head Fields => Head;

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

    /// <inheritdoc cref="HttpRequest.ReadWholeAsync(int)"/>
    internal abstract ValueTask<ReadOnlySequence<byte>> ReadWholeAsync(int most);

    /// <inheritdoc cref="HttpRequest.ReadAsync"/>
    internal abstract ValueTask<ReadOnlySequence<byte>> ReadAsync();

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

    private void CheckStatus(bool hasBody)
    {
        if (Status is < 200 or > 999)
            throw new InvalidOperationException($"{Status} is no status that a response ends with.");
        if (hasBody && HasNoBody)
            throw new InvalidOperationException($"A response of status {Status} has no body.");
    }

    /// <inheritdoc cref="HttpResponse.HasStarted"/>
    internal abstract bool HasStarted { get; }

    /// <inheritdoc cref="HttpResponse.Start"/>
    internal abstract void Start(ReadOnlySpan<byte> contentType, long length);

    /// <summary>A piece of the body, of which nothing is kept once this returns: it is copied by then. Over once the connection has room for the next.</summary>
    internal abstract ValueTask WriteAsync(ReadOnlySequence<byte> piece);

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
        Span<byte> into = location.Length <= OnStack / UriText.MostPerChar ? stackalloc byte[OnStack] : rented = ArrayPool<byte>.Shared.Rent(location.Length * UriText.MostPerChar);
        WriteField("location"u8, into[..UriText.WriteReference(location, into)]);
        if (rented is not null)
            ArrayPool<byte>.Shared.Return(rented);
    }

    // ---- A response that is there whole ---------------------------------------------------------------------

    /// <summary>The whole response.</summary>
    public abstract void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body);

    /// <summary>The same, of a body in several pieces.</summary>
    public void Respond(ReadOnlySpan<byte> contentType, in ReadOnlySequence<byte> body)
    {
        if (body.IsSingleSegment)
        {
            Respond(contentType, body.FirstSpan);
            return;
        }

        int length = checked((int)body.Length);
        byte[] whole = ArrayPool<byte>.Shared.Rent(length);
        body.CopyTo(whole);
        Respond(contentType, whole.AsSpan(0, length));
        ArrayPool<byte>.Shared.Return(whole);
    }

    /// <summary>The same, from memory that nobody changes any more: it may be read after this returns.</summary>
    public virtual void RespondWith(ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body) => Respond(contentType, body.Span);

    /// <summary>The whole response, compressed by Brotli or gzip for a client that takes it so, whichever it would rather have. <see cref="Json{T}(T)"/> and <see cref="Html(string)"/> do so by themselves.</summary>
    public void RespondCompressed(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body) => ResponseCompression.Respond(this, contentType, body);

    /// <summary>A response without a body.</summary>
    public void Respond(int status)
    {
        Status = status;
        Respond(default, default(ReadOnlySpan<byte>));
    }

    /// <summary>The whole response, a text.</summary>
    /// <param name="utf8">The text, in UTF-8: <c>"Hello!"u8</c>.</param>
    public void Text(ReadOnlySpan<byte> utf8) => Respond("text/plain; charset=utf-8"u8, utf8);

    /// <summary>The whole response, a text.</summary>
    /// <param name="text">The text. One that is there in UTF-8 already goes faster.</param>
    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        RespondText(text, isHtml: false);
    }

    /// <summary>The whole response, a page of HTML.</summary>
    /// <param name="utf8">The page, in UTF-8.</param>
    /// <remarks>What a client has had a say in is to be encoded before it is put there, by <see cref="WebUtility.HtmlEncode(string)"/>: it could be a script, which the browsers of others would run.</remarks>
    public void Html(ReadOnlySpan<byte> utf8) => ResponseCompression.RespondUnlessTold(this, "text/html; charset=utf-8"u8, utf8);

    /// <summary>The whole response, a page of HTML.</summary>
    /// <param name="html">The page. One that is there in UTF-8 already goes faster.</param>
    /// <inheritdoc cref="Html(ReadOnlySpan{byte})" path="/remarks"/>
    public void Html(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        RespondText(html, isHtml: true);
    }

    [SkipLocalsInit]
    private void RespondText(string text, bool isHtml)
    {
        const int OnStack = 512, MostPerChar = 3;
        byte[]? rented = null;
        Span<byte> into = text.Length <= OnStack / MostPerChar ? stackalloc byte[OnStack] : rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(text));
        into = into[..Encoding.UTF8.GetBytes(text, into)];
        if (isHtml)
            Html(into);
        else
            Text(into);
        if (rented is not null)
            ArrayPool<byte>.Shared.Return(rented);
    }

    /// <summary>
    /// The whole response, a file. A client that has this version of it already gets a 304 and no file, and one that has the beginning of it may ask for the rest, as with <see cref="Routes.MapFiles"/>: it goes as it is on
    /// the disk, piece by piece, and nothing of it is kept in memory. When there is no such file, the client gets a 404.
    /// </summary>
    /// <param name="path">Its path. If a client has a say in it, look at it first: it could name any file that the server may read. <see cref="Routes.MapFiles"/> does, for those of a directory.</param>
    /// <param name="contentType">What it is, <c>application/pdf</c>. By default, what the end of its name says.</param>
    /// <param name="downloadName">The name by which a browser is to save it, rather than show it. It may have any letter.</param>
    /// <param name="cacheControl">How long a client may go on with it, as <c>cache-control</c> says it. By default it asks each time whether the file has changed. With null nothing is said.</param>
    /// <exception cref="ArgumentException">There is no path, or one of the others is no value of a field.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not read it.</exception>
    public ValueTask SendFileAsync(string path, string? contentType = null, string? downloadName = null, string? cacheControl = "no-cache") =>
        StaticFiles.SendAsync(this, path, contentType, downloadName, cacheControl);

    /// <summary>The whole response, a value in JSON, compressed for a client that takes it so (<see cref="HttpResponse.MayBeCompressed"/>).</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="value">The value, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(T? value) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(this, value);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values.</param>
    public void Json<T>(ReadOnlySpan<T> values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(this, values);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(IEnumerable<T>? values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(this, values);

    /// <summary>The whole response: a problem that the client is told of, in JSON (<c>application/problem+json</c>, RFC 9457).</summary>
    /// <param name="status">The status, that of an error: 400 to 599.</param>
    /// <param name="detail">What is wrong with this request, for whoever sent it. What went wrong in the application is for its log.</param>
    /// <exception cref="ArgumentOutOfRangeException">The status is that of no error.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)] // a handler that refuses what it is given has this in its way: it is not to be slower for those that it serves
    public void Problem(int status, string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        Reply.CheckError(status);
        CheckNotStarted();
        Status = status;
        JsonBodies.Respond(this, ProblemDetails.Of(status, detail));
    }

    /// <summary>A number as text.</summary>
    public void RespondNumber(long value)
    {
        Span<byte> text = stackalloc byte[20];
        Utf8Formatter.TryFormat(value, text, out int length);
        Respond("text/plain"u8, text[..length]);
    }

    /// <summary>
    /// The connection as one of WebSockets, or the stream over HTTP/2 and HTTP/3, once the client has asked for it; null when it has not. A route of GET serves both.
    /// </summary>
    /// <param name="context">How large its messages may be, when its client is asked whether it is there, and whether messages are compressed. Nothing: as it is by default.</param>
    public virtual WebSocketLink? AcceptWebSocket(WebSocketAcceptContext? context = null) => null;
}
