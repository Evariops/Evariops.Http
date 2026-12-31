using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson;
using Evariops.Http.Json;
using Evariops.Http.Protocol;
using Evariops.Http.Routing;
using Evariops.Http.WebSockets;

namespace Evariops.Http;

/// <summary>
/// What the client asks, the same to a handler whatever the version of HTTP. Nothing of it is looked for before it is asked for here: a field, a value of the query or a cookie costs who reads it, and nobody else.
/// It is the handler's for as long as its <see cref="Exchange"/>.
/// </summary>
public readonly struct HttpRequest
{
    private readonly Exchange _exchange;

    internal HttpRequest(Exchange exchange) => _exchange = exchange;

    /// <inheritdoc cref="Exchange.Renumber"/>
    internal static void Renumber(in HttpRequest request, int number) => Exchange.Renumber(in request._exchange, number);

    // ---- What is asked for ------------------------------------------------------------------------------------

    /// <summary>The method of the request.</summary>
    public Verb Verb => _exchange.Core.Verb;

    /// <summary>
    /// The path, in the one form that all those have that mean the same (RFC 3986, 6.2.2): letters, digits and <c>-._~</c> are not escaped, the escapes of others are in upper case, and segments of one dot or two
    /// have been followed. An escaped slash is still escaped (<c>%2F</c>): it is part of a name. It is what routes are looked for by; <see cref="Target"/> is what was sent.
    /// </summary>
    public ReadOnlySpan<byte> Path => _exchange.Core.Path;

    /// <summary>The path and the query as they were sent, for who has to know: a signature may be of these bytes.</summary>
    public ReadOnlySpan<byte> Target => _exchange.Core.Target;

    /// <summary>What follows the question mark.</summary>
    public ReadOnlySpan<byte> Query => _exchange.Core.Query;

    /// <summary>The host that the client asked, and perhaps its port: the authority of the target when it has one, or the Host field.</summary>
    public ReadOnlySpan<byte> Authority => _exchange.Core.Authority;

    /// <summary>What a route that ends with <c>{*path}</c> left of the path to its handler, as it is in <see cref="Path"/>: an escaped slash is still escaped. Nothing, for another route.</summary>
    public ReadOnlySpan<byte> Rest => _exchange.Core.Rest;

    /// <summary>A parameter of the route: of <c>/users/{id}</c>, <c>id</c>.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="value">
    /// What the path has there, in UTF-8 and without escapes, which is never nothing but for <c>{*path}</c>. It may be anything, a slash that was escaped included: it is no name of a file until it was looked at.
    /// </param>
    /// <returns>False when the route has no such parameter.</returns>
    public bool TryGetParameter(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.Core.TryGetParameter(name, out value);

    /// <summary>A parameter of the route that is a number, a date, a <see cref="Guid"/> or the like.</summary>
    /// <typeparam name="T">What it is, written as it is in no language.</typeparam>
    /// <param name="name">Its name.</param>
    /// <param name="value">Its value.</param>
    /// <returns>False when it is not that, or the route has no such parameter.</returns>
    public bool TryGetParameter<T>(ReadOnlySpan<byte> name, [MaybeNullWhen(false)] out T value) where T : IUtf8SpanParsable<T>
    {
        value = default;
        return _exchange.Core.TryGetParameter(name, out ReadOnlySpan<byte> text) && (TryParseWhole(text, out value) || T.TryParse(text, CultureInfo.InvariantCulture, out value));
    }

    /// <summary>A value of the query: of <c>?page=2</c>, <c>page</c>.</summary>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">What follows the equals sign, in UTF-8 and without escapes, a plus sign being a space as in a form. Nothing, for one that has no such sign.</param>
    /// <returns>False when the query has none of that name.</returns>
    /// <exception cref="RequestException">The query has several of that name: the client gets it, unless it is caught, as a 400. <see cref="GetQueryValues"/> gives them all.</exception>
    public bool TryGetQuery(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool isFound = _exchange.Core.TryFindInQuery(name, out value);
        value = UnescapeForm(value);
        return isFound;
    }

    /// <summary>A value of the query that is a number, a date, a <see cref="Guid"/> or the like.</summary>
    /// <typeparam name="T">What it is, written as it is in no language.</typeparam>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">Its value.</param>
    /// <returns>False when it is not that, or the query has none of that name.</returns>
    /// <exception cref="RequestException">The query has several of that name, as for a text.</exception>
    public bool TryGetQuery<T>(ReadOnlySpan<byte> name, [MaybeNullWhen(false)] out T value) where T : IUtf8SpanParsable<T>
    {
        value = default;
        return _exchange.Core.TryFindInQuery(name, out ReadOnlySpan<byte> text) && (TryParseWhole(text, out value) || T.TryParse(UnescapeForm(text), CultureInfo.InvariantCulture, out value));
    }

    /// <summary>The values of the query that have one name, when there may be several: of <c>?tag=a&amp;tag=b</c>, those of <c>tag</c>. There may be none.</summary>
    /// <param name="name">Their name, in the case that it has.</param>
    /// <returns>What <c>foreach</c> goes over.</returns>
    public QueryValues GetQueryValues(ReadOnlySpan<byte> name) => new(_exchange.Core.Query, name);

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

    internal static ReadOnlySpan<byte> UnescapeForm(ReadOnlySpan<byte> text)
    {
        if (text.IndexOfAny((byte)'%', (byte)'+') < 0)
            return text;
        var into = new byte[text.Length];
        return into.AsSpan(0, UriText.UnescapeForm(text, into));
    }

    /// <summary>
    /// Whether the client asks for a WebSocket: for a route that has something else for who does not. <see cref="Exchange.AcceptWebSocket"/> opens it, and
    /// <see cref="Routes.MapWebSocket{T}(T, string, Func{WebSocketLink, ValueTask}, WebSocketAcceptContext)"/> is a route of nothing else.
    /// </summary>
    public bool IsWebSocket => _exchange.Core.IsWebSocket;

    // ---- Its fields -------------------------------------------------------------------------------------------

    /// <summary>A field of the request, by its name in any case. Those of the response are not among them.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="value">Its value. That of one that came in several lines is all of theirs, with commas between them, which is what HTTP has it be (RFC 9110, 5.2): none is left out without a word.</param>
    /// <returns>False when the client sent none.</returns>
    public bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.Core.TryGetHeader(name, out value);

    /// <summary>How many lines of fields the head of the request has.</summary>
    public int HeaderCount => _exchange.Core.HeaderCount;

    /// <summary>A line of the fields, by its place among them.</summary>
    public void GetHeader(int index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.Core.GetHeader(index, out name, out value);

    /// <summary>A cookie of the request. It is looked for in what the client sent, and nothing is made of the others.</summary>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">
    /// Its value, without the escapes that <see cref="HttpResponse.AddCookie"/> writes. A client may send what it likes: a value that says who somebody is has to be one that nobody can guess, nor make up.
    /// </param>
    /// <returns>False when the client sent none of that name. Of two, the first is taken: that of the more precise path.</returns>
    public bool TryGetCookie(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool isFound = _exchange.Core.Fields.TryGetCookie(name, out value);
        if (value.Contains((byte)'%'))
        {
            var into = new byte[value.Length];
            if (UriText.TryUnescape(value, into, out int length)) // otherwise it is somebody else's, who does not write escapes
                value = into.AsSpan(0, length);
        }

        return isFound;
    }

    /// <summary>
    /// A field that came behind the body, whatever the case of its name: there once the body was read to its end. A client that says there what it should
    /// have said before is not to be believed, which is why those are not among the fields of the request.
    /// </summary>
    public bool TryGetTrailer(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.Core.Fields.TryGetTrailer(name, out value);

    // ---- Its body ---------------------------------------------------------------------------------------------

    /// <summary>The length the client gave to the body, or null: it did not say.</summary>
    public long? ContentLength => _exchange.Core.ContentLength;

    /// <summary>
    /// The bytes that the body of this request may have: those that the server lets it have (<see cref="HttpServerLimits.MaxRequestBodySize"/>), unless its handler says otherwise here before it reads it. Null: there is
    /// no bound. A body that has more is a 413, that whoever reads it gets as a <see cref="RequestException"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is less than 0.</exception>
    public long? MaxRequestBodySize
    {
        get => _exchange.Core.MaxRequestBodySize;
        set => _exchange.Core.MaxRequestBodySize = value;
    }

    /// <summary>
    /// What the last read has brought: all of the body, by <see cref="ReadWholeAsync()"/>, or the next piece of it, by <see cref="ReadAsync"/>. It is the memory of the server itself, and a span, which C# lets nobody keep: neither in a
    /// field, nor until after an <c>await</c>. What has to last longer is copied, <c>Body.ToArray()</c>, or goes by <see cref="CopyToAsync"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is one, and it was not read.</exception>
    public ReadOnlySpan<byte> Body => _exchange.Core.Body;

    /// <summary>Waits for the whole body, which <see cref="Body"/> is then. One longer than <paramref name="most"/> bytes is refused, whatever <see cref="MaxRequestBodySize"/> is.</summary>
    /// <param name="most">The bytes that it may have.</param>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask ReadWholeAsync(int most) => _exchange.Core.LendWholeAsync(most);

    /// <summary>Waits for the whole body, which <see cref="Body"/> is then. One longer than <see cref="MaxRequestBodySize"/> is refused.</summary>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask ReadWholeAsync() => _exchange.Core.LendWholeAsync(MostAtOnce);

    /// <summary>What fits in an array, of what the body may have.</summary>
    private int MostAtOnce => (int)Math.Min(_exchange.Core.MostOfBody, 1 << 30);

    /// <summary>The whole body, a value in JSON.</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="most">The bytes that it may have, whatever <see cref="MaxRequestBodySize"/> is.</param>
    /// <returns>The value, which is not of this exchange: it may be kept. Null when the body is <c>null</c>, or there is none.</returns>
    /// <exception cref="RequestException">
    /// The client gets it, unless it is caught, and is told why: a 400 for what does not read as such a value, a 413 for more than may be, and a 415 for a body that does not say that it is JSON in UTF-8
    /// (<c>application/json</c>).
    /// </exception>
    public ValueTask<T?> ReadJsonAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(_exchange.Core, most);

    /// <summary>The whole body, a value in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?> ReadJsonAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(_exchange.Core, MostAtOnce);

    /// <summary>The whole body, an array of values in JSON.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(_exchange.Core, most);

    /// <summary>The whole body, an array of values in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(_exchange.Core, MostAtOnce);

    /// <summary>
    /// Waits for the next piece of the body, which <see cref="Body"/> is then, in the place of the one before: <c>while (await request.ReadAsync()) Use(request.Body);</c>. All together, they may have as many bytes as
    /// <see cref="MaxRequestBodySize"/> says.
    /// </summary>
    /// <returns>False once the body is over.</returns>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask<bool> ReadAsync() => _exchange.Core.LendNextAsync();

    /// <summary>Copies what is left of the body to a stream, a file for one, as it comes. All of it may have as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <param name="destination">Where to. It stays open.</param>
    /// <param name="cancellationToken">Gives up. What was written by then stays.</param>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        _ = _exchange.Core; // of a request that is over, that is said at once
        return CopyAsync(destination, cancellationToken);
    }

    private async ValueTask CopyAsync(Stream destination, CancellationToken cancellationToken)
    {
        const int Most = 64 * 1024;
        byte[] own = ArrayPool<byte>.Shared.Rent(Most); // a stream may still read what it was given when its caller has given up: that is never the memory of the server
        while (await _exchange.Core.LendNextAsync().ConfigureAwait(false))
        {
            for (int at = 0, count; at < _exchange.Core.Body.Length; at += count)
            {
                count = Math.Min(_exchange.Core.Body.Length - at, own.Length);
                _exchange.Core.Body.Slice(at, count).CopyTo(own);
                await destination.WriteAsync(own.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
        }

        ArrayPool<byte>.Shared.Return(own); // and not when it has failed, for the same reason
    }
}
