using System.Net;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;
using Microsoft.Extensions.Logging;

namespace Evariops.Http;

/// <summary>
/// What a server is before it is one: where it listens, what it is given, and its settings, in any order. <see cref="Build"/> looks at all of it together, says what does not go with the rest, and gives the server, to which routes
/// are added. Nothing of this may be said later, and nobody can try: the server has none of these methods.
/// </summary>
/// <example>
/// <code>
/// await using HttpServer app = HttpServer.CreateBuilder()
///     .Listen("https://*")
///     .UseCertificate("site.crt", "site.key")
///     .Build();
/// </code>
/// </example>
public sealed class HttpServerBuilder
{
    private enum Kind
    {
        Any,
        Http2,
        Proxied,
        Http3,
    }

    private readonly record struct Place(string Url, ListenUrl Where, Kind Kind);

    private readonly List<Place> _places = [];
    private readonly List<TlsCertificate> _certificates = [];
    private readonly HttpServerOptions _options = new();
    private Router _router = new();
    private TlsKeyExchanges _keyExchanges = TlsKeyExchanges.PostQuantum;
    private TlsCryptography _cryptography = TlsCryptography.OfSystem;
    private ListensToHttp3? _listensToHttp3; // of another library, which knows UDP
    private Http3Beside? _http3;
    private bool _isBuilt;

    internal HttpServerBuilder()
    {
    }

    /// <summary>What may still be changed, or an error: the server is there, and would know nothing of it.</summary>
    private HttpServerBuilder Before(Action change)
    {
        if (_isBuilt)
            throw new InvalidOperationException("The server is built already.");
        change();
        return this;
    }

    private HttpServerBuilder Add(string[] urls, Kind kind, bool? isHttps, string why)
    {
        ArgumentNullException.ThrowIfNull(urls);
        return Before(() =>
        {
            foreach (string url in urls)
            {
                ListenUrl where = ListenUrl.Parse(url);
                if (isHttps is { } has && has != where.IsHttps)
                    throw new ArgumentException($"'{url}' {why}", nameof(urls));
                _places.Add(new Place(url, where, kind));
            }
        });
    }

    // ---- Where it listens -------------------------------------------------------------------------------------

    /// <summary>
    /// Listens to addresses, for HTTP/1.1 and HTTP/2. Over TLS, <c>https://</c>, a client chooses, and there has to be a certificate (<see cref="UseCertificate(string, string)"/>). In clear, one that speaks HTTP/2 does so from its first byte
    /// on, as those of gRPC do, and is served so: no client goes from one to the other on the way.
    /// </summary>
    /// <param name="urls">
    /// Where: <c>http://localhost:8080</c>, for this machine alone; <c>https://*</c>, for all that reach it, by IPv4 and by IPv6; or one of its addresses, <c>http://10.0.0.1:8080</c>, <c>http://[::1]:8080</c>. Without a port, it is 80, or
    /// 443 over TLS. Port 0 takes a free one, that <see cref="HttpServer.Addresses"/> tells, but for <c>localhost</c>, which is two addresses.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">One does not say where to listen.</exception>
    public HttpServerBuilder Listen(params string[] urls) => Add(urls, Kind.Any, isHttps: null, "");

    /// <summary>Listens to addresses for HTTP/2 in clear, and for nothing else: those of <see cref="Listen"/> have HTTP/1.1 too.</summary>
    /// <param name="urls">Where, as <see cref="Listen"/> takes it: <c>http://localhost:8081</c>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">One does not say where to listen, or is not in clear.</exception>
    public HttpServerBuilder ListenHttp2(params string[] urls) => Add(urls, Kind.Http2, isHttps: false, "is not in clear: over TLS, clients choose HTTP/2 themselves, at an address of Listen.");

    /// <summary>
    /// Listens to addresses for a proxy or a load balancer that carries TCP, and says as each connection begins whose it is: by the PROXY protocol of HAProxy, in either version. <see cref="Exchange.Client"/> is the client
    /// then, and not that proxy, and the connections of one client are counted together (<see cref="HttpServerLimits.MaxConcurrentConnectionsPerAddress"/>).
    /// </summary>
    /// <remarks>
    /// It is for such proxies alone: a connection of another than <see cref="HttpServerOptions.TrustedProxies"/> is closed, and so is one that does not begin with that protocol. What asks the server directly, as what looks
    /// whether it is well, is to do it at another address. HTTP/3 is not beside this one: it does not come over TCP.
    /// </remarks>
    /// <param name="urls">Where, as <see cref="Listen"/> takes it. With <c>https://</c>, the proxy carries the TLS of the clients as it is.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">One does not say where to listen.</exception>
    public HttpServerBuilder ListenProxyProtocol(params string[] urls) => Add(urls, Kind.Proxied, isHttps: null, "");

    /// <summary>Listens to addresses for HTTP/3 alone, by what another library has for it.</summary>
    internal HttpServerBuilder ListenHttp3(string[] urls, ListensToHttp3 listens)
    {
        Before(() => _listensToHttp3 = listens);
        return Add(urls, Kind.Http3, isHttps: true, "is in clear, and HTTP/3 never is.");
    }

    // ---- What it is given -------------------------------------------------------------------------------------

    /// <summary>Gives it a certificate for its addresses of <c>https://</c>, from its files. The server renews it as they change.</summary>
    /// <param name="certificate">The file of the certificate and of those that vouch for it, in PEM.</param>
    /// <param name="key">The file of its private key, in PEM. It is of ECDSA on the curve P-384, of RSA with 2048 bits or more, or of ML-DSA-87.</param>
    /// <inheritdoc cref="TlsCertificate(string, string)" path="/exception"/>
    /// <returns>This builder.</returns>
    public HttpServerBuilder UseCertificate(string certificate, string key) => UseCertificate(new TlsCertificate(certificate, key));

    /// <summary>Gives it certificates for its addresses of <c>https://</c>, of any hosts and of any kinds, <see cref="TlsCertificate.ForDevelopment"/> among them. They go with those that it has already.</summary>
    /// <param name="certificates">
    /// The certificates. A client gets one of the host that it asks for, and of those the one that signs best, by what it takes. The first of a kind is for the clients that name no host, or one that no certificate is of.
    /// </param>
    /// <returns>This builder.</returns>
    public HttpServerBuilder UseCertificate(params TlsCertificate[] certificates)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        foreach (TlsCertificate one in certificates)
            ArgumentNullException.ThrowIfNull(one, nameof(certificates));
        return Before(() => _certificates.AddRange(certificates));
    }

    /// <summary>
    /// Says how the clients of its addresses of <c>https://</c> may exchange keys, when it is not to be by what is post-quantum (<see cref="TlsKeyExchanges.PostQuantum"/>), which it is without this. A client gets the best that it has, and is
    /// refused if it has none.
    /// </summary>
    /// <param name="keyExchanges">One, or several: <c>TlsKeyExchanges.PostQuantum | TlsKeyExchanges.X25519</c> takes older clients too, whose exchanges a quantum computer could open one day.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">It is none.</exception>
    public HttpServerBuilder UseKeyExchanges(TlsKeyExchanges keyExchanges)
    {
        TlsGroup.Check(keyExchanges);
        return Before(() => _keyExchanges = keyExchanges);
    }

    /// <summary>Has its TLS made by other algorithms than those of the system.</summary>
    internal HttpServerBuilder UseCryptography(TlsCryptography cryptography) => Before(() => _cryptography = cryptography);

    /// <summary>Has another library serve HTTP/3 beside each address of <c>https://</c>, and its clients told so.</summary>
    /// <param name="listens">Begins to listen at an address, for an offer of <c>h3</c>.</param>
    /// <param name="announcedPort">The port that clients are told, when it is not the one that is listened to.</param>
    internal HttpServerBuilder UseHttp3(ListensToHttp3 listens, int? announcedPort) => Before(() => _http3 = new Http3Beside(listens, announcedPort));

    /// <summary>Gives it routes that are there already, for a server that shares them with another. Without this it has none, and they are added to the server.</summary>
    /// <param name="router">The routes. None may be added once a server that has them has started.</param>
    /// <returns>This builder.</returns>
    public HttpServerBuilder UseRouter(Router router)
    {
        ArgumentNullException.ThrowIfNull(router);
        return Before(() => _router = router);
    }

    /// <summary>
    /// Says what the server writes of itself to: where it listens, a handler that failed, a certificate that comes to its end, clients that it refuses. It is a logger of .NET, which those of others are too, that of
    /// OpenTelemetry for one. Without this, it is the standard error, by a thread that keeps nobody waiting.
    /// </summary>
    /// <remarks>Called on the thread where it happens, several at once: one that waits for a disk keeps connections waiting. What clients bring about has a line for each reason and each minute at the most.</remarks>
    /// <param name="logger">The logger, or null: nowhere.</param>
    /// <returns>This builder.</returns>
    public HttpServerBuilder UseLogger(ILogger? logger) => Before(() => _options.Logger = logger);

    // ---- Its settings -----------------------------------------------------------------------------------------

    /// <summary>Changes its settings, whose defaults will do for most: <c>Configure(options => options.Limits.MaxRequestBodySize = 100_000_000)</c>.</summary>
    /// <param name="change">What changes them. It is called at once, and what it is given may be changed until the server is built.</param>
    /// <returns>This builder.</returns>
    public HttpServerBuilder Configure(Action<HttpServerOptions> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Before(() => change(_options));
    }

    // ---- The server ---------------------------------------------------------------------------------------------

    /// <summary>Makes the server, which has no route of its own yet and does not listen. A builder makes one.</summary>
    /// <returns>The server.</returns>
    /// <exception cref="InvalidOperationException">Something does not go with the rest, or is missing: the message says what, and by which address.</exception>
    /// <exception cref="ArgumentException">No client would get one of the certificates, for those before it are of all its hosts.</exception>
    public HttpServer Build()
    {
        Before(Check);
        TlsOffer? tls = _certificates.Count == 0 ? null : TlsOffer.Of(_keyExchanges, _certificates, _cryptography, TlsOffer.Http(_options.OffersHttp2)), http3 = tls?.For(TlsOffer.Http3);
        _isBuilt = true;
        var server = new HttpServer(_router, _options, _http3);
        foreach (Place place in _places)
        {
            for (int i = 0; i < place.Where.Addresses.Length; i++)
            {
                IPEndPoint address = place.Where.Addresses[i];
                TlsOffer? its = !place.Where.IsHttps ? null : place.Kind == Kind.Http3 ? http3 : tls;
                Func<ListenerContext, ServerListener>? listens = place.Kind == Kind.Http3 ? context => _listensToHttp3!(address, its!, context) : null;
                server.Add(new HttpServer.Endpoint(address, its, place.Kind == Kind.Http2, listens) { MayBeMissing = i > 0, IsProxied = place.Kind == Kind.Proxied });
            }
        }

        return server;
    }

    /// <summary>What nobody could see at one line alone: each says what to do about it.</summary>
    private void Check()
    {
        Place? overTls = Find(static p => p.Where.IsHttps), proxied = Find(static p => p.Kind == Kind.Proxied);
        if (overTls is { } secure && _certificates.Count == 0)
            throw new InvalidOperationException($"'{secure.Url}' takes a certificate: UseCertificate(\"site.crt\", \"site.key\"), or UseCertificate(TlsCertificate.ForDevelopment()) on your own machine.");
        if (overTls is null && _certificates.Count > 0)
            throw new InvalidOperationException("There is a certificate, and no address of https:// to show it at: the server would speak in clear alone. Listen(\"https://*\") is one.");
        if (_http3 is not null && Find(static p => p.Kind == Kind.Any && p.Where.IsHttps) is null)
            throw new InvalidOperationException("HTTP/3 goes beside an address of https:// that clients reach themselves, and there is none: Listen(\"https://*\") is one.");
        if (_http3 is not null && Find(static p => p.Kind == Kind.Http3) is { } alone)
            throw new InvalidOperationException($"HTTP/3 is beside each address of https:// already, by UseHttp3, and '{alone.Url}' is one of its own, by ListenHttp3: it is one way or the other.");
        if (proxied is { } behind && _options.TrustedProxies.Count == 0)
            throw new InvalidOperationException($"'{behind.Url}' is for proxies that speak the PROXY protocol, which are to be named, by Configure(options => options.TrustedProxies = [...]): any client could name another address than its own.");
    }

    private Place? Find(Predicate<Place> which) => _places.FindIndex(which) is >= 0 and var at ? _places[at] : null;
}
