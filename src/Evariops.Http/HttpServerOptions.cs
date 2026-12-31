using System.Net;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;
using Microsoft.Extensions.Logging;

namespace Evariops.Http;

/// <summary>The settings of a server, whose defaults will do for most (<see cref="HttpServerBuilder.Configure"/>). They are changed until it is built, and not after: a change that comes too late is an error.</summary>
public sealed class HttpServerOptions
{
    private bool _isFixed;

    internal HttpServerOptions()
    {
    }

    /// <summary>The server is there: what is said from here on, it would not know of.</summary>
    internal HttpServerOptions Fix()
    {
        _isFixed = true;
        Limits.Fix();
        return this;
    }

    private T InTime<T>(T value) => _isFixed ? throw new InvalidOperationException("The server is built already, with the settings that it had then.") : value;

    /// <summary>What carries the connections, and the datagrams of HTTP/3: io_uring where the system has it, unless it is told otherwise.</summary>
    public HttpTransport Transport { get; set => field = InTime(value); }

    /// <summary>
    /// Whether handlers may block their thread, on a lock, a <c>Task.Result</c> or a synchronous call. False, the default: on io_uring, they are run by the
    /// ring that received their request, and one that blocks keeps every other connection of that ring waiting. True: by the thread pool, which is
    /// slower. Over .NET's sockets, and over HTTP/3, they always are.
    /// </summary>
    public bool HandlersMayBlock { get; set => field = InTime(value); }

    /// <summary>What clients may ask of the server: how many they are, how long they may be there, and how much they may send.</summary>
    public HttpServerLimits Limits { get; internal set; } = new();

    /// <summary>
    /// Whether the JSON and the pages that the server writes are compressed, by Brotli or gzip, for the clients that take them so (<c>accept-encoding</c>): true, unless it is told otherwise. False is for a server behind a proxy
    /// that does it, or one that has better to do with its processor. A handler may say otherwise of its own response (<see cref="HttpResponse.MayBeCompressed"/>).
    /// </summary>
    public bool CompressesResponses { get; set => field = InTime(value); } = true;

    /// <summary>Whether clients may choose HTTP/2 as well as HTTP/1.1 over TLS: they may, unless it is told otherwise.</summary>
    public bool OffersHttp2 { get; set => field = InTime(value); } = true;

    /// <summary>
    /// The proxies that stand between the server and its clients, by their networks: what they say of whom a request is of is believed, and <see cref="Exchange.Client"/> and <see cref="Exchange.IsHttps"/> tell it. None
    /// unless told: any client could say as much of itself.
    /// </summary>
    /// <remarks>
    /// Those that speak HTTP say it by <c>X-Forwarded-For</c>, which each has to add to, and <c>X-Forwarded-Proto</c>, which it has to set: nginx and HAProxy do so once they are told, and leave them as the client wrote
    /// them otherwise. Those that carry TCP say it by the PROXY protocol, at an address of theirs (<see cref="HttpServerBuilder.ListenProxyProtocol"/>). One that carries TCP and does not is not to be
    /// named here: it does not see what its clients write in their requests.
    /// </remarks>
    public IReadOnlyList<IPNetwork> TrustedProxies { get; set => field = InTime(value ?? throw new ArgumentNullException(nameof(value))); } = [];

    /// <summary>How long the requests that run have to end once the server stops: 30 seconds by default. What is left is cut then.</summary>
    public TimeSpan ShutdownTimeout { get; set => field = InTime(value >= TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Nobody waits for less than nothing.")); } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The connections that the kernel keeps until they are accepted, for each address: 512 by default. For HTTP/3, the handshakes under way from which on a client has to show
    /// that it is at its address before the server does anything for it.
    /// </summary>
    public int Backlog { get; set => field = InTime(value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A server that keeps no connection until it is accepted has none.")); } = 512;

    /// <inheritdoc cref="HttpServerBuilder.UseLogger"/>
    internal ILogger? Logger { get; set; } = StandardError.Instance;

    /// <summary>
    /// Whether the log (<see cref="HttpServerBuilder.UseLogger"/>) has the requests too, as ASP.NET Core writes them: a line when one starts, and one when it has its response, with its status, its length and how long it took. False unless it is
    /// told: these lines cost more than most requests do.
    /// </summary>
    /// <remarks>They have the query, as those of ASP.NET Core do: mind what your clients put there. The standard error loses those that it has no time for, and counts them.</remarks>
    public bool LogsRequests { get; set => field = InTime(value); }

    /// <summary>
    /// Told of each request that a handler served, once it has its response: for a log of your own form, <see cref="LogsRequests"/> being that of ASP.NET Core. Called on the thread that served it, several at once, and quick: the connection waits for it.
    /// Beside this, the server has metrics and traces for whoever listens to those of .NET, a <c>Meter</c> and an <c>ActivitySource</c> of the name <c>Evariops.Http</c>.
    /// </summary>
    public ServedHandler? Served { get; set => field = InTime(value); }
}
