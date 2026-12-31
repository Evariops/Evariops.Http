using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.WebSockets;

namespace Evariops.Http;

/// <summary>
/// A request and its response, the same to a handler whatever the version of HTTP: what is read of the client is its <see cref="Request"/>, and all that it is sent is its <see cref="Response"/>. The rest is of both: whose they
/// are, and by what they came.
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

    /// <summary>What it gets: the status, the fields, and the body, whole or piece by piece.</summary>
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
}
