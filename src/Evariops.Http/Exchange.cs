using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Http.Compression;
using Evariops.Http.Files;
using Evariops.Http.Json;
using Evariops.Http.WebSockets;

namespace Evariops.Http;

/// <summary>
/// A request and its response, the same to a handler whatever the version of HTTP. What is read of the client is its <see cref="Request"/>, and what it is sent beside its body is its <see cref="Response"/>; a response
/// that is there whole is given here.
/// </summary>
/// <remarks>
/// It is the handler's until what it returned has ended, and is of that request and of no other: the server uses its memory for the next one, which may be somebody else's. What goes on after the handler, a task that nobody
/// waited for, gets an <see cref="ObjectDisposedException"/> from whatever it asks of it, and never what the next client says, nor a say in what that one gets. It is to take what it needs before.
/// </remarks>
public readonly struct Exchange
{
    private readonly ExchangeCore _core;
    private readonly int _number; // of the request, among those that it serves

    internal Exchange(ExchangeCore core) => (_core, _number) = (core, core.Number);

    /// <summary>Has a value be of another request, where it is: those that the core keeps, and gives by reference. What a handler has is a copy, that stays what it was. The number alone is written, for the rest is the same.</summary>
    internal static void Renumber(in Exchange exchange, int number) => Unsafe.AsRef(in exchange._number) = number;

    /// <summary>What has the request and its response, as long as they are those of this one.</summary>
    /// <exception cref="ObjectDisposedException">The request is over.</exception>
    internal ExchangeCore Core
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ExchangeCore core = _core;
            if (_number != core.Number)
                ThrowOver(_number);
            return core;
        }
    }

    /// <summary>In the place of the number of a request that has become a WebSocket.</summary>
    internal const int OfSocket = -1;

    private static void ThrowOver(int number) => throw new ObjectDisposedException(nameof(Exchange), number == OfSocket
        ? "The request is over: it is a WebSocket now. What is needed of it is to be read before that one is accepted."
        : "The request is over, and so is its exchange: another may be served in its place. What goes on after a handler is to take what it needs before the handler ends.");

    /// <summary>What the client asks.</summary>
    public ref readonly HttpRequest Request => ref Core.Request;

    /// <summary>What it gets: the status, the fields, and a body that is written piece by piece.</summary>
    public ref readonly HttpResponse Response => ref Core.Response;

    /// <summary>
    /// Where the client is, or null: it has left already, or the host does not say. Behind a proxy that the server was told to trust (<see cref="HttpServerOptions.TrustedProxies"/>), whom that one says that the
    /// request is of, with port 0 when it does not say it; and otherwise the proxy itself.
    /// </summary>
    public IPEndPoint? Client => Core.Client;

    /// <summary>
    /// Whether the client asked over TLS: that of the server, or that of a proxy that the server was told to trust (<see cref="HttpServerOptions.TrustedProxies"/>), which says so by <c>X-Forwarded-Proto</c>, or as the
    /// connection began (<see cref="HttpServer.ListenProxyProtocol(string, Tls.TlsCertificate[])"/>). It is what a URL of the application begins with, for its clients: <c>https</c> or <c>http</c>.
    /// </summary>
    public bool IsHttps => Core.IsHttps;

    /// <summary>
    /// Cancelled once nobody waits for the response any more, while a handler still makes it: the client has given the request up or left, or it was cut for being too slow. A handler gives it to what it waits for, and
    /// one that ends by an <see cref="OperationCanceledException"/> because of it has not failed. One that goes on does no harm.
    /// </summary>
    /// <remarks>
    /// Over HTTP/1.1, a client that ends its side is taken to have left, for that is all that is seen of one that does: a response is sent all the same, since it may have said only that it has no other request. One that
    /// leaves with more than 64 KB of its body behind it that nobody has read is not seen until they are. What is registered here is to be disposed with the handler.
    /// </remarks>
    public CancellationToken ClientLeft => Core.ClientLeft;

    /// <summary>The version of HTTP that it speaks (<see cref="HttpVersion"/>).</summary>
    public Version Version => Core.Version;

    /// <summary>
    /// Opens the WebSocket that the client asks for: the connection becomes one, or the stream over HTTP/2 and HTTP/3. What the handler needs of its <see cref="Request"/> it reads before: that one is over from here on.
    /// <see cref="Routes.MapWebSocket{T}(T, string, Func{WebSocketLink, ValueTask}, WebSocketAcceptContext)"/> does so by itself.
    /// </summary>
    /// <param name="context">How large its messages may be, when its client is asked whether it is there, and whether messages are compressed. Nothing: as it is by default.</param>
    /// <exception cref="RequestException">
    /// The client asks for none, or for one that cannot be opened. It is told so, unless this is caught: a 426 over HTTP/1.1, or a 400. A route that has something else for it looks at
    /// <see cref="HttpRequest.IsWebSocket"/> first.
    /// </exception>
    /// <exception cref="InvalidOperationException">The request has its response already.</exception>
    public WebSocketLink AcceptWebSocket(WebSocketAcceptContext? context = null) => Core.AcceptWebSocket(context);

    /// <summary>The whole response.</summary>
    public void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body) => Core.Respond(contentType, body);

    /// <summary>The same, from memory that nobody changes any more: it may be read after this returns.</summary>
    public void RespondWith(ReadOnlySpan<byte> contentType, ReadOnlyMemory<byte> body) => Core.RespondWith(contentType, body);

    /// <summary>A response without a body.</summary>
    public void Respond(int status) => Core.Respond(status);

    /// <summary>The whole response: a problem that the client is told of, in JSON (<c>application/problem+json</c>, RFC 9457).</summary>
    /// <param name="status">The status, that of an error: 400 to 599.</param>
    /// <param name="detail">What is wrong with this request, for whoever sent it. What went wrong in the application is for its log.</param>
    /// <exception cref="ArgumentOutOfRangeException">The status is that of no error.</exception>
    public void Problem(int status, string detail) => Core.Problem(status, detail);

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

    /// <summary>The whole response, compressed by Brotli or gzip for a client that takes it so, whichever it would rather have. <see cref="Json{T}(T)"/> and <see cref="Html(string)"/> do so by themselves.</summary>
    public void RespondCompressed(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body) => ResponseCompression.Respond(Core, contentType, body);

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
    public void Html(ReadOnlySpan<byte> utf8) => ResponseCompression.RespondUnlessTold(Core, "text/html; charset=utf-8"u8, utf8);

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
        return StaticFiles.SendAsync(Core, directory.FullName, name, contentType, downloadName, cacheControl);
    }

    /// <summary>The whole response, a value in JSON, compressed for a client that takes it so (<see cref="HttpResponse.MayBeCompressed"/>).</summary>
    /// <typeparam name="T">What it is: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="value">The value, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(T? value) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(Core, value);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values.</param>
    public void Json<T>(ReadOnlySpan<T> values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(Core, values);

    /// <summary>The whole response, an array of values in JSON.</summary>
    /// <typeparam name="T">What they are: a type that is marked <see cref="SimdJsonSerializableAttribute"/>.</typeparam>
    /// <param name="values">The values, or null, which is <c>null</c> in JSON too.</param>
    public void Json<T>(IEnumerable<T>? values) where T : ISimdJsonSerializable<T> => JsonBodies.Respond(Core, values);

    /// <summary>A number as text.</summary>
    public void RespondNumber(long value)
    {
        Span<byte> text = stackalloc byte[20];
        Utf8Formatter.TryFormat(value, text, out int length);
        Respond("text/plain"u8, text[..length]);
    }
}
