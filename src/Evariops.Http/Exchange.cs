using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Http.Compression;
using Evariops.Http.Json;
using Evariops.Http.Protocol;
using Evariops.Http.Routing;
using Evariops.Http.WebSockets;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http;

/// <summary>A request and its response, the same to a handler whatever the version of HTTP. It is the handler's until what it returned has ended.</summary>
public abstract class Exchange
{
    private protected Head Head = null!;
    private int _target, _targetLength, _path, _pathLength, _queryLength; // in the head

    private protected Exchange()
    {
    }

    // For who watches over the server (Observer)
    internal bool IsWatched, IsActive, IsWatchedAsHttps;
    internal long BeganAt;
    internal System.Diagnostics.Activity? Activity;
    internal Hosting.RequestLog? Log;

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

    /// <summary>Whether the response has begun.</summary>
    internal abstract bool HasBegun { get; }

    /// <summary>The method of the request.</summary>
    public Verb Verb { get; private protected set; }

    /// <summary>The method of a request whose <see cref="Verb"/> is <see cref="Verb.Other"/>.</summary>
    internal string? UnknownVerb;

    private protected void SetVerb(ReadOnlySpan<byte> method)
    {
        Verb = Verbs.Parse(method);
        UnknownVerb = Verb == Verb.Other ? Encoding.ASCII.GetString(method) : null;
    }

    /// <summary>
    /// The path, in the one form that all those have that mean the same (RFC 3986, 6.2.2): letters, digits and <c>-._~</c> are not escaped, the escapes of others are in upper case, and segments of one dot or two
    /// have been followed. An escaped slash is still escaped (<c>%2F</c>): it is part of a name. It is what routes are looked for by; <see cref="Target"/> is what was sent.
    /// </summary>
    public ReadOnlySpan<byte> Path => Head.Bytes.AsSpan(_path, _pathLength);

    /// <summary>The path and the query as they were sent, for who has to know: a signature may be of these bytes.</summary>
    public ReadOnlySpan<byte> Target => Head.Bytes.AsSpan(_target, _targetLength);

    /// <summary>What follows the question mark.</summary>
    public ReadOnlySpan<byte> Query => _queryLength == 0 ? default : Head.Bytes.AsSpan(_target + _targetLength - _queryLength, _queryLength);

    /// <summary>The host that the client asked, and perhaps its port: the authority of the target when it has one, or the Host field.</summary>
    public ReadOnlySpan<byte> Authority => _authorityLength > 0 ? Head.Bytes.AsSpan(_authority, _authorityLength) : TryGetHeader("host"u8, out ReadOnlySpan<byte> host) ? host : default;

    private int _authority, _authorityLength;

    private protected void SetAuthority(int at, int length)
    {
        _authority = at;
        _authorityLength = length;
    }

    /// <summary>What a route that ends with <c>{*path}</c> left of the path to its handler, as it is in <see cref="Path"/>: an escaped slash is still escaped. Nothing, for another route.</summary>
    public ReadOnlySpan<byte> Rest => Path[RestAt..];

    internal int RestAt;

    /// <summary>What serves the request, once it was found: if it has parameters, or if somebody watches over the server.</summary>
    internal Route? Route;

    internal RouteValues Values;

    /// <summary>A parameter of the route: of <c>/users/{id}</c>, <c>id</c>.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="value">
    /// What the path has there, in UTF-8 and without escapes, which is never nothing but for <c>{*path}</c>. It may be anything, a slash that was escaped included: it is no name of a file until it was looked at.
    /// </param>
    /// <returns>False when the route has no such parameter.</returns>
    public bool TryGetParameter(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (Route is not { } route)
            return false;
        for (int i = 0; i < route.Parameters.Length; i++)
        {
            if (!name.SequenceEqual(route.Parameters[i]))
                continue;
            value = Path.Slice((int)(Values[i] >> 16), (int)(Values[i] & 0xffff));
            if (_path != _target && value.Contains((byte)'%')) // one that has escapes was put in its normal form
                value = Unescape(value);
            return true;
        }

        return false;
    }

    /// <summary>A parameter of the route that is a number, a date, a <see cref="Guid"/> or the like.</summary>
    /// <typeparam name="T">What it is, written as it is in no language.</typeparam>
    /// <param name="name">Its name.</param>
    /// <param name="value">Its value.</param>
    /// <returns>False when it is not that, or the route has no such parameter.</returns>
    public bool TryGetParameter<T>(ReadOnlySpan<byte> name, [MaybeNullWhen(false)] out T value) where T : IUtf8SpanParsable<T>
    {
        value = default;
        return TryGetParameter(name, out ReadOnlySpan<byte> text) && (TryParseWhole(text, out value) || T.TryParse(text, CultureInfo.InvariantCulture, out value));
    }

    /// <summary>Whether an escape of the path is not whole: it is as it was sent, and is that of nothing.</summary>
    internal bool HasWrongPath { get; private set; }

    private protected void SetTarget(int at, int length)
    {
        ReadOnlySpan<byte> target = Head.Bytes.AsSpan(at, length);
        int question = target.IndexOf((byte)'?');
        (_target, _targetLength) = (at, length);
        _path = at;
        _pathLength = question < 0 ? length : question;
        _queryLength = question < 0 ? 0 : length - question - 1;
        HasWrongPath = false;
        if (UriText.MayNotBeNormal(target[.._pathLength]))
            NormalizePath();
    }

    /// <summary>The path in its normal form, behind the head: what was sent stays as it is.</summary>
    private void NormalizePath()
    {
        Head head = Head;
        if (_pathLength > Watch.Limits.MaxRequestLineSize)
            return; // it is refused for that
        int at = head.Used;
        head.Ensure(at + _pathLength);
        HasWrongPath = !UriText.TryNormalize(Path, head.Bytes.AsSpan(at, _pathLength), out int length);
        if (HasWrongPath)
            return;
        head.Used = at + length;
        (_path, _pathLength) = (at, length);
    }

    /// <summary>The first field of the request that has this name, whatever its case.</summary>
    public bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => Head.TryGet(name, out value);

    /// <summary>All of its fields, for who looks for several.</summary>
    internal Head Fields => Head;

    /// <summary>How many fields the head of the request has.</summary>
    public int HeaderCount => Head.Count;

    /// <summary>A field of the request, by its place among them.</summary>
    public void GetHeader(int index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = Head.NameOf(Head.Fields[index]);
        value = Head.ValueOf(Head.Fields[index]);
    }

    /// <summary>A value of the query: of <c>?page=2</c>, <c>page</c>. The last one of that name counts.</summary>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">What follows the equals sign, in UTF-8 and without escapes, a plus sign being a space as in a form. Nothing, for one that has no such sign.</param>
    /// <returns>False when the query has none of that name.</returns>
    public bool TryGetQuery(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool isFound = TryFindInQuery(name, out value);
        value = UnescapeForm(value);
        return isFound;
    }

    /// <summary>The same, as it was sent.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindInQuery(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        bool isFound = false;
        ReadOnlySpan<byte> query = Query;
        while (!query.IsEmpty)
        {
            int end = query.IndexOf((byte)'&');
            ReadOnlySpan<byte> pair = end < 0 ? query : query[..end];
            query = end < 0 ? default : query[(end + 1)..];
            if (pair.StartsWith(name) && (pair.Length == name.Length || pair[name.Length] == '='))
            {
                value = pair.Length == name.Length ? default : pair[(name.Length + 1)..];
                isFound = true;
            }
            else if (HasEscapedName(pair, name))
            {
                value = pair.IndexOf((byte)'=') is >= 0 and var equals ? pair[(equals + 1)..] : default;
                isFound = true;
            }
        }

        return isFound;
    }

    /// <summary>Whether a pair has this name, written with escapes. There is one where the two begin to differ, or it has another: that is seen at once of most.</summary>
    private static bool HasEscapedName(ReadOnlySpan<byte> pair, ReadOnlySpan<byte> name)
    {
        int at = 0;
        while (at < pair.Length && at < name.Length && pair[at] == name[at])
            at++;
        if (at >= pair.Length || pair[at] is not ((byte)'%' or (byte)'+'))
            return false;
        int equals = pair.IndexOf((byte)'=');
        return UnescapeForm(equals < 0 ? pair : pair[..equals]).SequenceEqual(name);
    }

    /// <summary>A value of the query that is a number, a date, a <see cref="Guid"/> or the like.</summary>
    /// <typeparam name="T">What it is, written as it is in no language.</typeparam>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">Its value.</param>
    /// <returns>False when it is not that, or the query has none of that name.</returns>
    public bool TryGetQuery<T>(ReadOnlySpan<byte> name, [MaybeNullWhen(false)] out T value) where T : IUtf8SpanParsable<T>
    {
        value = default;
        return TryFindInQuery(name, out ReadOnlySpan<byte> text) && (TryParseWhole(text, out value) || T.TryParse(UnescapeForm(text), CultureInfo.InvariantCulture, out value));
    }

    /// <summary>Whole numbers are most of what is asked for, and most are digits alone: they go faster. False of another value, and of any that .NET has to read.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseWhole<T>(ReadOnlySpan<byte> text, [MaybeNullWhen(false)] out T value)
    {
        if (typeof(T) == typeof(int) && Utf8Parser.TryParse(text, out int number, out int used) && used == text.Length)
        {
            value = (T)(object)number;
            return true;
        }

        if (typeof(T) == typeof(long) && Utf8Parser.TryParse(text, out long large, out used) && used == text.Length)
        {
            value = (T)(object)large;
            return true;
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> Unescape(ReadOnlySpan<byte> text)
    {
        var into = new byte[text.Length];
        return UriText.TryUnescape(text, into, out int length) ? into.AsSpan(0, length) : default;
    }

    private static ReadOnlySpan<byte> UnescapeForm(ReadOnlySpan<byte> text)
    {
        if (text.IndexOfAny((byte)'%', (byte)'+') < 0)
            return text;
        var into = new byte[text.Length];
        return into.AsSpan(0, UriText.UnescapeForm(text, into));
    }

    // ---- The body of the request ----------------------------------------------------------------------------

    /// <summary>The length the client gave to the body, or null: it did not say.</summary>
    public abstract long? ContentLength { get; }

    private const long OfServer = -1;
    private long _mostBody = OfServer;

    /// <summary>
    /// The bytes that the body of this request may have: those that the server lets it have (<see cref="HttpServerLimits.MaxRequestBodySize"/>), unless its handler says otherwise here before it reads it. Null: there is
    /// no bound. A body that has more is a 413, that whoever reads it gets as a <see cref="RequestException"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is less than 0.</exception>
    public long? MaxRequestBodySize
    {
        get => _mostBody == OfServer ? Watch.Limits.MaxRequestBodySize : _mostBody == long.MaxValue ? null : _mostBody;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value ?? 0, nameof(value));
            _mostBody = value ?? long.MaxValue;
        }
    }

    /// <summary>The same, where no bound is a number too.</summary>
    private protected long MostOfBody => _mostBody == OfServer ? Watch.Limits.MaxRequestBodySize ?? long.MaxValue : _mostBody;

    /// <summary>The whole body, once it has come: it stays as it is until the exchange ends. One longer than <paramref name="most"/> bytes is refused, whatever <see cref="MaxRequestBodySize"/> is.</summary>
    /// <param name="most">The bytes that it may have.</param>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public abstract ValueTask<ReadOnlySequence<byte>> ReadWholeAsync(int most);

    /// <summary>The whole body, once it has come: it stays as it is until the exchange ends. One longer than <see cref="MaxRequestBodySize"/> is refused.</summary>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask<ReadOnlySequence<byte>> ReadWholeAsync() => ReadWholeAsync(MostAtOnce);

    /// <summary>What fits in an array, of what the body may have.</summary>
    private int MostAtOnce => (int)Math.Min(MostOfBody, 1 << 30);

    /// <summary>The whole body, a value in JSON.</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="most">The bytes that it may have, whatever <see cref="MaxRequestBodySize"/> is.</param>
    /// <returns>The value, which is not of this exchange: it may be kept. Null when the body is <c>null</c>, or there is none.</returns>
    /// <exception cref="RequestException">
    /// The client gets it, unless it is caught, and is told why: a 400 for what does not read as such a value, a 413 for more than may be, and a 415 for a body that does not say that it is JSON in UTF-8
    /// (<c>application/json</c>).
    /// </exception>
    public ValueTask<T?> ReadJsonAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(this, most);

    /// <summary>The whole body, a value in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?> ReadJsonAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(this, MostAtOnce);

    /// <summary>The whole body, an array of values in JSON.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(this, most);

    /// <summary>The whole body, an array of values in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(this, MostAtOnce);

    /// <summary>What has come of the body since the last call, which it takes the place of. Empty: the body is over. All together, it may have as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public abstract ValueTask<ReadOnlySequence<byte>> ReadAsync();

    /// <summary>
    /// A field that came behind the body, whatever the case of its name: there once the body was read to its end. A client that says there what it should
    /// have said before is not to be believed, which is why those are not among the fields of the request.
    /// </summary>
    public bool TryGetTrailer(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => Head.TryGetTrailer(name, out value);

    // ---- The response ---------------------------------------------------------------------------------------

    /// <summary>The status of the response, 200 unless it is told another.</summary>
    public int Status { get; set; } = 200;

    /// <summary>One more field.</summary>
    /// <param name="name">Its name, in lower case. Not one of those that frame the response, which are the server's: <c>content-length</c>, <c>transfer-encoding</c>, <c>connection</c>...</param>
    /// <param name="value">Its value, on one line and without space around it.</param>
    /// <exception cref="ArgumentException">HTTP has no such field: written as it is, it could end the response, and begin another.</exception>
    public void AddHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (FieldKinds.Of(name) is not (FieldKind.Other or FieldKind.Cookie) || !Grammar.IsWholeValue(value))
            throw new ArgumentException("This is no field that a response may have.");
        WriteField(name, value);
    }

    /// <summary>One more field, of a part of the server that has made sure of it already (<see cref="AddHeader"/>).</summary>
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

    /// <summary>The whole response, compressed for a client that accepts it.</summary>
    public void RespondCompressed(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        TryGetHeader("accept-encoding"u8, out ReadOnlySpan<byte> accepted);
        ResponseCompression.Respond(this, contentType, body, accepted);
    }

    /// <summary>Starts a response whose body is written piece by piece. A <paramref name="length"/> of -1: it is not known.</summary>
    public abstract void Start(ReadOnlySpan<byte> contentType, long length);

    /// <summary>A piece of the body. Over once the connection has room for the next.</summary>
    public abstract ValueTask WriteAsync(ReadOnlySequence<byte> piece);

    /// <summary>Whether a file goes to the client as it is on the disk, so that nobody has to read it (<see cref="WriteFileAsync"/>): nothing encrypts it, nor cuts it in frames.</summary>
    [SupportedOSPlatformGuard("linux")]
    internal virtual bool TakesFiles => false;

    /// <summary>
    /// The next piece of a file, for a response that was started with the length of all that is sent of it. Over once the connection has room for the next. Tells the length of the piece: 0 when the file is
    /// shorter than it was.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal virtual ValueTask<int> WriteFileAsync(RingFileSource file, long offset, long count) => throw new NotSupportedException();

    /// <summary>
    /// Has what was written leave now, the head of the response included. Without it, small pieces over HTTP/1.1 leave together, when there are enough of
    /// them, or when the handler reads the body or ends.
    /// </summary>
    public abstract ValueTask FlushAsync();

    /// <summary>
    /// A field that goes behind the body of a response that was started, until its handler ends. Over HTTP/1.1, only a response whose length was not told
    /// has room for it: another goes without.
    /// </summary>
    /// <param name="name">Its name, as for <see cref="AddHeader"/>.</param>
    /// <param name="value">Its value, on one line.</param>
    /// <exception cref="ArgumentException">HTTP has no such field.</exception>
    /// <exception cref="InvalidOperationException">The response was not started.</exception>
    public void AddTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (FieldKinds.Of(name) is not (FieldKind.Other or FieldKind.Cookie) || !Grammar.IsWholeValue(value))
            throw new ArgumentException("This is no field that a response may have.");
        if (!HasStarted)
            throw new InvalidOperationException("The response has not started: this may go before its body.");
        WriteTrailer(name, value);
    }

    private protected abstract void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value);

    /// <summary>Whether a response was given or started.</summary>
    public abstract bool HasStarted { get; }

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
    [SkipLocalsInit]
    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const int OnStack = 512, MostPerChar = 3;
        byte[]? rented = null;
        Span<byte> into = text.Length <= OnStack / MostPerChar ? stackalloc byte[OnStack] : rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(text));
        Text(into[..Encoding.UTF8.GetBytes(text, into)]);
        if (rented is not null)
            ArrayPool<byte>.Shared.Return(rented);
    }

    /// <summary>The whole response, a value in JSON.</summary>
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

    private protected void ResetRequest()
    {
        Status = 200;
        RestAt = 0;
        Route = null;
        UnknownVerb = null;
        _mostBody = OfServer;
        _authorityLength = 0;
    }
}
