using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson;
using Evariops.Http.Json;
using Evariops.Http.Protocol;
using Evariops.Http.Routing;

namespace Evariops.Http;

/// <summary>
/// What the client asks, the same to a handler whatever the version of HTTP. Nothing of it is looked for before it is asked for here: a field, a value of the query or a cookie costs who reads it, and nobody else.
/// It is the handler's for as long as its <see cref="Exchange"/>.
/// </summary>
public sealed class HttpRequest
{
    private readonly Exchange _exchange;

    internal HttpRequest(Exchange exchange) => _exchange = exchange;

    // ---- What is asked for ------------------------------------------------------------------------------------

    /// <summary>The method of the request.</summary>
    public Verb Verb => _exchange.Verb;

    /// <summary>
    /// The path, in the one form that all those have that mean the same (RFC 3986, 6.2.2): letters, digits and <c>-._~</c> are not escaped, the escapes of others are in upper case, and segments of one dot or two
    /// have been followed. An escaped slash is still escaped (<c>%2F</c>): it is part of a name. It is what routes are looked for by; <see cref="Target"/> is what was sent.
    /// </summary>
    public ReadOnlySpan<byte> Path => _exchange.Path;

    /// <summary>The path and the query as they were sent, for who has to know: a signature may be of these bytes.</summary>
    public ReadOnlySpan<byte> Target => _exchange.Target;

    /// <summary>What follows the question mark.</summary>
    public ReadOnlySpan<byte> Query => _exchange.Query;

    /// <summary>The host that the client asked, and perhaps its port: the authority of the target when it has one, or the Host field.</summary>
    public ReadOnlySpan<byte> Authority => _exchange.Authority;

    /// <summary>What a route that ends with <c>{*path}</c> left of the path to its handler, as it is in <see cref="Path"/>: an escaped slash is still escaped. Nothing, for another route.</summary>
    public ReadOnlySpan<byte> Rest => _exchange.Rest;

    /// <summary>A parameter of the route: of <c>/users/{id}</c>, <c>id</c>.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="value">
    /// What the path has there, in UTF-8 and without escapes, which is never nothing but for <c>{*path}</c>. It may be anything, a slash that was escaped included: it is no name of a file until it was looked at.
    /// </param>
    /// <returns>False when the route has no such parameter.</returns>
    public bool TryGetParameter(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        Exchange exchange = _exchange;
        value = default;
        if (exchange.Route is not { } route)
            return false;
        for (int i = 0; i < route.Parameters.Length; i++)
        {
            if (!name.SequenceEqual(route.Parameters[i]))
                continue;
            value = exchange.Path.Slice((int)(exchange.Values[i] >> 16), (int)(exchange.Values[i] & 0xffff));
            if (exchange.HasOtherPath && value.Contains((byte)'%')) // one that has escapes was put in its normal form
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

    /// <summary>A value of the query as it was sent.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindInQuery(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        bool isFound = false;
        ReadOnlySpan<byte> query = _exchange.Query;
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

    // ---- Its fields -------------------------------------------------------------------------------------------

    /// <summary>The first field of the request that has this name, whatever its case. Those of the response are not among them.</summary>
    public bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.TryGetHeader(name, out value);

    /// <summary>How many fields the head of the request has.</summary>
    public int HeaderCount => _exchange.Fields.Count;

    /// <summary>A field of the request, by its place among them.</summary>
    public void GetHeader(int index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        Head head = _exchange.Fields;
        name = head.NameOf(head.Fields[index]);
        value = head.ValueAt(index);
    }

    /// <summary>A cookie of the request. It is looked for in what the client sent, and nothing is made of the others.</summary>
    /// <param name="name">Its name, in the case that it has.</param>
    /// <param name="value">
    /// Its value, without the escapes that <see cref="HttpResponse.AddCookie"/> writes. A client may send what it likes: a value that says who somebody is has to be one that nobody can guess, nor make up.
    /// </param>
    /// <returns>False when the client sent none of that name. Of two, the first is taken: that of the more precise path.</returns>
    public bool TryGetCookie(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool isFound = _exchange.Fields.TryGetCookie(name, out value);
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
    public bool TryGetTrailer(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => _exchange.Fields.TryGetTrailer(name, out value);

    // ---- Its body ---------------------------------------------------------------------------------------------

    /// <summary>The length the client gave to the body, or null: it did not say.</summary>
    public long? ContentLength => _exchange.ContentLength;

    /// <summary>
    /// The bytes that the body of this request may have: those that the server lets it have (<see cref="HttpServerLimits.MaxRequestBodySize"/>), unless its handler says otherwise here before it reads it. Null: there is
    /// no bound. A body that has more is a 413, that whoever reads it gets as a <see cref="RequestException"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">It is less than 0.</exception>
    public long? MaxRequestBodySize
    {
        get => _exchange.MaxRequestBodySize;
        set => _exchange.MaxRequestBodySize = value;
    }

    /// <summary>The whole body, once it has come: it stays as it is until the exchange ends. One longer than <paramref name="most"/> bytes is refused, whatever <see cref="MaxRequestBodySize"/> is.</summary>
    /// <param name="most">The bytes that it may have.</param>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask<ReadOnlySequence<byte>> ReadWholeAsync(int most) => _exchange.ReadWholeAsync(most);

    /// <summary>The whole body, once it has come: it stays as it is until the exchange ends. One longer than <see cref="MaxRequestBodySize"/> is refused.</summary>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask<ReadOnlySequence<byte>> ReadWholeAsync() => _exchange.ReadWholeAsync(MostAtOnce);

    /// <summary>What fits in an array, of what the body may have.</summary>
    private int MostAtOnce => (int)Math.Min(_exchange.MostOfBody, 1 << 30);

    /// <summary>The whole body, a value in JSON.</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="most">The bytes that it may have, whatever <see cref="MaxRequestBodySize"/> is.</param>
    /// <returns>The value, which is not of this exchange: it may be kept. Null when the body is <c>null</c>, or there is none.</returns>
    /// <exception cref="RequestException">
    /// The client gets it, unless it is caught, and is told why: a 400 for what does not read as such a value, a 413 for more than may be, and a 415 for a body that does not say that it is JSON in UTF-8
    /// (<c>application/json</c>).
    /// </exception>
    public ValueTask<T?> ReadJsonAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(_exchange, most);

    /// <summary>The whole body, a value in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?> ReadJsonAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadAsync<T>(_exchange, MostAtOnce);

    /// <summary>The whole body, an array of values in JSON.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>(int most) where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(_exchange, most);

    /// <summary>The whole body, an array of values in JSON, of as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <inheritdoc cref="ReadJsonAsync{T}(int)"/>
    public ValueTask<T?[]?> ReadJsonArrayAsync<T>() where T : ISimdJsonSerializable<T> => JsonBodies.ReadArrayAsync<T>(_exchange, MostAtOnce);

    /// <summary>What has come of the body since the last call, which it takes the place of. Empty: the body is over. All together, it may have as many bytes as <see cref="MaxRequestBodySize"/> says.</summary>
    /// <exception cref="RequestException">The client gets it, unless it is caught: a 413 for more than may be.</exception>
    public ValueTask<ReadOnlySequence<byte>> ReadAsync() => _exchange.ReadAsync();
}
