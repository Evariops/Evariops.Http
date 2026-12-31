using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http;

/// <summary>
/// What the client gets, the same to a handler whatever the version of HTTP: its status and its fields, and its body when it is written piece by piece. One that is there whole goes by the <see cref="Exchange"/>
/// itself: <see cref="Exchange.Text(string)"/>, <see cref="Exchange.Json{T}(T)"/>, <see cref="Exchange.Respond(int)"/>. It is the handler's for as long as that one.
/// </summary>
public readonly struct HttpResponse
{
    private readonly Exchange _exchange;

    internal HttpResponse(Exchange exchange) => _exchange = exchange;

    /// <inheritdoc cref="Exchange.Renumber"/>
    internal static void Renumber(in HttpResponse response, int number) => Exchange.Renumber(in response._exchange, number);

    /// <summary>The status of the response, 200 unless it is told another.</summary>
    /// <exception cref="InvalidOperationException">It is told another once the response has started: the client has it already.</exception>
    public int Status
    {
        get => _exchange.Core.Status;
        set => InTime().Status = value;
    }

    /// <summary>Whether a response was given or started. Its status and its fields have left then, or are about to.</summary>
    public bool HasStarted => _exchange.Core.HasStarted;

    /// <summary>
    /// Whether <see cref="Exchange.Json{T}(T)"/> and <see cref="Exchange.Html(string)"/>, and what a handler returns as JSON or as a page, are compressed when the client takes them so: as
    /// <see cref="HttpServerOptions.CompressesResponses"/> says, unless the handler says otherwise before it responds. One whose response has a secret beside something that somebody else may choose is to say no: over TLS
    /// too, its length would tell of that secret, guess after guess (BREACH).
    /// </summary>
    /// <exception cref="InvalidOperationException">It is said once the response has started, compressed or not.</exception>
    public bool MayBeCompressed
    {
        get => _exchange.Core.MayBeCompressed;
        set => InTime().MayBeCompressed = value;
    }

    /// <summary>One more field.</summary>
    /// <param name="name">Its name, in lower case. Not one of those that frame the response, which are the server's: <c>content-length</c>, <c>transfer-encoding</c>, <c>connection</c>...</param>
    /// <param name="value">Its value, on one line and without space around it.</param>
    /// <exception cref="ArgumentException">HTTP has no such field: written as it is, it could end the response, and begin another.</exception>
    /// <exception cref="InvalidOperationException">The response has started already.</exception>
    public void AddHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        Check(name, value);
        Add(name, value);
    }

    /// <summary>One more field, whose value is a text.</summary>
    /// <param name="name">Its name, in lower case. Not one of those that frame the response, which are the server's: <c>content-length</c>, <c>transfer-encoding</c>, <c>connection</c>...</param>
    /// <param name="value">Its value, in ASCII, on one line and without space around it. HTTP has no one way to write anything else: who knows how the client reads it gives the bytes.</param>
    /// <exception cref="ArgumentException">HTTP has no such field.</exception>
    /// <exception cref="InvalidOperationException">The response has started already.</exception>
    [SkipLocalsInit]
    public void AddHeader(ReadOnlySpan<byte> name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[]? rented = null;
        Span<byte> into = value.Length <= OnStack ? stackalloc byte[OnStack] : rented = ArrayPool<byte>.Shared.Rent(value.Length);
        try
        {
            if (Ascii.FromUtf16(value, into, out int length) != OperationStatus.Done)
                throw new ArgumentException("The value of a field is in ASCII.", nameof(value));
            AddHeader(name, into[..length]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>One more field, whose name and value are texts. One that is written in the code goes faster in UTF-8: <c>"x-frame-options"u8</c>.</summary>
    /// <param name="name">Its name, in any case: it is sent in lower case, as HTTP/2 has it.</param>
    /// <param name="value">Its value, as for the others.</param>
    /// <exception cref="ArgumentException">HTTP has no such field, or it is one of the server's.</exception>
    /// <exception cref="InvalidOperationException">The response has started already.</exception>
    [SkipLocalsInit]
    public void AddHeader(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        Span<byte> into = stackalloc byte[OnStack];
        if (Ascii.ToLower(name, into, out int length) != OperationStatus.Done)
            throw new ArgumentException("This is no name of a field.", nameof(name)); // too long, or not in ASCII
        AddHeader(into[..length], value);
    }

    private void Add(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => InTime().AddKnown(name, value);

    /// <summary>What is said of a response too late is an error of the handler: it cannot go with this one, and is of no other.</summary>
    private ExchangeCore InTime()
    {
        ExchangeCore core = _exchange.Core;
        if (core.HasStarted)
            throw new InvalidOperationException("The response has started: its status and its fields have left with it.");
        return core;
    }

    private const int OnStack = 256;

    /// <summary>Has a browser keep a cookie, and send it back with its next requests (<see cref="HttpRequest.TryGetCookie"/>).</summary>
    /// <param name="name">Its name: letters, digits and few signs.</param>
    /// <param name="value">Its value, any text: what a cookie cannot have is escaped, and read back as it was.</param>
    /// <param name="options">To whom the browser gives it back, and for how long. Without them, it is as closed as a session wants it (<see cref="CookieOptions"/>).</param>
    /// <exception cref="ArgumentException">No browser would take it: by its name, by its length, or by what its options say together.</exception>
    /// <exception cref="InvalidOperationException">The response has started already.</exception>
    public void AddCookie(string name, string value, CookieOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        Add("set-cookie"u8, (options ?? CookieOptions.Default).Write(name, value, isDeleted: false));
    }

    /// <summary>Has a browser forget a cookie.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="options">Those that it was given with: of another path or another domain, it is another cookie.</param>
    /// <exception cref="ArgumentException">There can be none of that name with these options.</exception>
    /// <exception cref="InvalidOperationException">The response has started already.</exception>
    public void DeleteCookie(string name, CookieOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        Add("set-cookie"u8, (options ?? CookieOptions.Default).Write(name, "", isDeleted: true));
    }

    /// <summary>
    /// A field that goes behind the body of a response that was started, until its handler ends. Over HTTP/1.1, only a response whose length was not told
    /// has room for it: another goes without.
    /// </summary>
    /// <param name="name">Its name, as for <see cref="AddHeader(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>.</param>
    /// <param name="value">Its value, on one line.</param>
    /// <exception cref="ArgumentException">HTTP has no such field.</exception>
    /// <exception cref="InvalidOperationException">The response was not started.</exception>
    public void AddTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        Check(name, value);
        if (!HasStarted)
            throw new InvalidOperationException("The response has not started: this may go before its body.");
        _exchange.Core.WriteTrailer(name, value);
    }

    private static void Check(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (FieldKinds.Of(name) is not (FieldKind.Other or FieldKind.Cookie) || !Grammar.IsWholeValue(value))
            throw new ArgumentException("This is no field that a response may have.");
    }

    /// <summary>Starts a response whose body is written piece by piece. A <paramref name="length"/> of -1: it is not known.</summary>
    public void Start(ReadOnlySpan<byte> contentType, long length) => _exchange.Core.Start(contentType, length);

    /// <summary>A piece of the body. Over once the connection has room for the next.</summary>
    public ValueTask WriteAsync(ReadOnlySequence<byte> piece) => _exchange.Core.WriteAsync(piece);

    /// <summary>A piece of the body, a text. Over once the connection has room for the next.</summary>
    /// <param name="text">The text, that is sent in UTF-8. One that is there in UTF-8 already goes faster.</param>
    public ValueTask WriteAsync(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetByteCount(text));
        return WriteRented(rented, Encoding.UTF8.GetBytes(text, rented));
    }

    /// <summary>A piece of the body, a text in UTF-8 or any bytes: <c>"Hello!"u8</c>. Over once the connection has room for the next.</summary>
    /// <param name="piece">The bytes, which are copied before this returns. Large ones are better given as a <see cref="ReadOnlySequence{T}"/>: they are copied once less.</param>
    public ValueTask WriteAsync(ReadOnlySpan<byte> piece)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(piece.Length);
        piece.CopyTo(rented);
        return WriteRented(rented, piece.Length);
    }

    private ValueTask WriteRented(byte[] rented, int length)
    {
        try
        {
            return _exchange.Core.WriteAsync(new ReadOnlySequence<byte>(rented, 0, length)); // what is waited for is room: the piece itself is copied already
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Has what was written leave now, the head of the response included. Without it, small pieces over HTTP/1.1 leave together, when there are enough of
    /// them, or when the handler reads the body or ends.
    /// </summary>
    public ValueTask FlushAsync() => _exchange.Core.FlushAsync();
}
