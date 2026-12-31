using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Http.Compression;
using Evariops.Http.Files;
using Evariops.Http.Json;
using Evariops.Http.Protocol;

namespace Evariops.Http;

/// <summary>
/// What the client gets, the same to a handler whatever the version of HTTP: a status, fields and a body. One that is there whole goes at once, by <see cref="Text(string)"/>, <see cref="Json{T}(T)"/>,
/// <see cref="Send(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> and the like; another is begun by <see cref="Start"/>, and written piece by piece. It is the handler's for as long as its <see cref="Exchange"/>.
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
    /// Whether <see cref="Json{T}(T)"/> and <see cref="Html(string)"/>, and what a handler returns as JSON or as a page, are compressed when the client takes them so: as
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

    // ---- A response that is there whole ---------------------------------------------------------------------

    /// <summary>The whole response, bytes of any type.</summary>
    /// <param name="contentType">What they are: <c>"image/png"u8</c>.</param>
    /// <param name="body">The bytes, which are copied before this returns.</param>
    public void Send(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body) => _exchange.Core.Respond(contentType, body);

    /// <summary>The same, of bytes that nobody ever changes: they may be read after this returns, and are not copied where that can be spared.</summary>
    /// <param name="contentType">What they are.</param>
    /// <param name="body">The bytes, that stay what they are for as long as the application runs.</param>
    public void SendStatic(ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body) => _exchange.Core.RespondWith(contentType, body);

    /// <summary>The whole response, a status without a body: <c>SendStatus(401)</c>.</summary>
    /// <param name="status">The status, from 200 on.</param>
    public void SendStatus(int status) => _exchange.Core.Respond(status);

    /// <summary>The whole response: a problem that the client is told of, in JSON (<c>application/problem+json</c>, RFC 9457).</summary>
    /// <param name="status">The status, that of an error: 400 to 599.</param>
    /// <param name="detail">What is wrong with this request, for whoever sent it. What went wrong in the application is for its log.</param>
    /// <exception cref="ArgumentOutOfRangeException">The status is that of no error.</exception>
    public void Problem(int status, string detail) => _exchange.Core.Problem(status, detail);

    /// <summary>The whole response, bytes of any type that are in several pieces.</summary>
    /// <param name="contentType">What they are.</param>
    /// <param name="body">The bytes, which are copied before this returns.</param>
    public void Send(ReadOnlySpan<byte> contentType, in ReadOnlySequence<byte> body)
    {
        if (body.IsSingleSegment)
        {
            Send(contentType, body.FirstSpan);
            return;
        }

        int length = checked((int)body.Length);
        byte[] whole = ArrayPool<byte>.Shared.Rent(length);
        body.CopyTo(whole);
        Send(contentType, whole.AsSpan(0, length));
        ArrayPool<byte>.Shared.Return(whole);
    }

    /// <summary>The whole response, compressed by Brotli or gzip for a client that takes it so, whichever it would rather have. <see cref="Json{T}(T)"/> and <see cref="Html(string)"/> do so by themselves.</summary>
    public void SendCompressed(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body) => ResponseCompression.Respond(_exchange.Core, contentType, body);

    /// <summary>The whole response, a text.</summary>
    /// <param name="utf8">The text, in UTF-8: <c>"Hello!"u8</c>.</param>
    public void Text(ReadOnlySpan<byte> utf8) => Send("text/plain; charset=utf-8"u8, utf8);

    /// <summary>The whole response, a text.</summary>
    /// <param name="text">The text. One that is there in UTF-8 already goes faster.</param>
    public void Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        SendText(text, isHtml: false);
    }

    /// <summary>The whole response, a page of HTML.</summary>
    /// <param name="utf8">The page, in UTF-8.</param>
    /// <remarks>What a client has had a say in is to be encoded before it is put there, by <see cref="WebUtility.HtmlEncode(string)"/>: it could be a script, which the browsers of others would run.</remarks>
    public void Html(ReadOnlySpan<byte> utf8) => ResponseCompression.RespondUnlessTold(_exchange.Core, "text/html; charset=utf-8"u8, utf8);

    /// <summary>The whole response, a page of HTML.</summary>
    /// <param name="html">The page. One that is there in UTF-8 already goes faster.</param>
    /// <inheritdoc cref="Html(ReadOnlySpan{byte})" path="/remarks"/>
    public void Html(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        SendText(html, isHtml: true);
    }

    [SkipLocalsInit]
    private void SendText(string text, bool isHtml)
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
    /// <param name="directory">The directory that it is in, or below: <c>new DirectoryInfo("/srv/invoices")</c>. Nothing outside of it is sent, but what a link in it names.</param>
    /// <param name="name">Its name there, <c>7.pdf</c> or <c>2026/7.pdf</c>, which a client may have a say in: one that leads elsewhere, as <c>../secret</c> or <c>/etc/passwd</c>, is that of no file.</param>
    /// <param name="contentType">What it is, <c>application/pdf</c>. By default, what the end of its name says.</param>
    /// <param name="downloadName">The name by which a browser is to save it, rather than show it. It may have any letter.</param>
    /// <param name="cacheControl">How long a client may go on with it, as <c>cache-control</c> says it. By default it asks each time whether the file has changed. With null nothing is said.</param>
    /// <exception cref="ArgumentException">The type or <c>cache-control</c> is no value of a field.</exception>
    /// <exception cref="UnauthorizedAccessException">The server may not read it.</exception>
    public ValueTask SendFileAsync(DirectoryInfo directory, string name, string? contentType = null, string? downloadName = null, string? cacheControl = "no-cache")
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        return StaticFiles.SendAsync(_exchange.Core, directory.FullName, name, contentType, downloadName, cacheControl);
    }

    /// <summary>The whole response, a value in JSON, compressed for a client that takes it so (<see cref="MayBeCompressed"/>).</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="value">The value, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(T? value) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(_exchange.Core, value);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values.</param>
    public void Json<T>(ReadOnlySpan<T> values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(_exchange.Core, values);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(IEnumerable<T>? values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(_exchange.Core, values);

    /// <summary>The whole response, a whole number as a text.</summary>
    /// <param name="value">The number.</param>
    public void Number(long value)
    {
        Span<byte> text = stackalloc byte[20];
        Utf8Formatter.TryFormat(value, text, out int length);
        Send("text/plain"u8, text[..length]);
    }

    // ---- One that is written piece by piece -----------------------------------------------------------------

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
