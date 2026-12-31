using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Network;

namespace Evariops.Http;

/// <summary>An HTTP server: it listens, serves each connection by its routes, watches over all of them once a second, and stops without cutting a request.</summary>
public sealed class HttpServer : IRoutes, IAsyncDisposable
{
    private sealed class Endpoint(IPEndPoint address, TlsOffer? tls, bool isHttp2, Func<ListenerContext, ServerListener>? listens = null)
    {
        public readonly IPEndPoint Address = address;
        public readonly TlsOffer? Tls = tls;
        public readonly bool IsHttp2 = isHttp2;
        public readonly Func<ListenerContext, ServerListener>? Listens = listens;

        /// <summary>Whether the server does without it on a machine that has no such address.</summary>
        public bool MayBeMissing { get; init; }

        /// <summary>Whether each of its connections begins with what a proxy says of it (<see cref="ProxyHeader"/>).</summary>
        public bool IsProxied { get; init; }

        /// <summary>Where HTTP/3 is, for its connections to tell.</summary>
        public byte[]? Announces;

        /// <summary>Who is told of its connections.</summary>
        public Observer Observer = Observer.None;
    }

    private readonly Router _router;
    private readonly HttpServerOptions _options;
    private readonly Journal _journal;
    private readonly List<Endpoint> _endpoints = [];
    private readonly Lock _hold = new(); // of what follows, up to the connections
    private Http3Beside? _http3;
    private (ServerListener Listener, Endpoint Endpoint)[] _listeners = [];
    private Task[] _accepting = [];
    private TlsCertificate[] _certificates = [];
    private Timer? _timer;
    private Task? _stopped;

    private readonly ConcurrentDictionary<ServerConnection, Endpoint> _connections = new();
    private readonly ClientCounts? _clients; // null: an address may have them all
    private readonly TrustedProxies? _proxies;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _open = 1; // the connections, and the server itself until it stops
    private int _isLooking, _isFollowing;
    private uint _looks;

    /// <summary>Makes a server that has no route and does not listen yet.</summary>
    public HttpServer()
        : this(new Router())
    {
    }

    /// <summary>Makes a server that has no route and does not listen yet.</summary>
    /// <param name="options">Its settings, when the defaults will not do.</param>
    public HttpServer(HttpServerOptions options)
        : this(new Router(), options)
    {
    }

    /// <summary>Makes a server that does not listen yet, for routes that are there already.</summary>
    /// <param name="router">What serves the requests. None may be added to it once the server has started.</param>
    /// <param name="options">Its settings, when the defaults will not do.</param>
    public HttpServer(Router router, HttpServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        _router = router;
        _options = options ?? new HttpServerOptions();
        _journal = new Journal(_options.Logger);
        ArgumentNullException.ThrowIfNull(_options.Limits, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.Backlog, nameof(options));
        int most = _options.Limits.MaxConcurrentConnections, ofOne = _options.Limits.MaxConcurrentConnectionsPerAddress ?? most - most / 4;
        if (ofOne < most)
            _clients = new ClientCounts(ofOne);
        ArgumentNullException.ThrowIfNull(_options.TrustedProxies, nameof(options));
        if (_options.TrustedProxies.Count > 0)
            _proxies = new TrustedProxies(_options.TrustedProxies);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.ShutdownTimeout, TimeSpan.Zero, nameof(options));
    }

    void IRoutes.Add(Verb verb, string path, Handler handler) => ((IRoutes)_router).Add(verb, path, handler);

    /// <summary>Adds an endpoint of HTTP/1.1 and HTTP/2 in clear, by its URL.</summary>
    /// <remarks>A client that speaks HTTP/2 does so from its first byte on, as those of gRPC do, and is served so. No client goes from one to the other on the way.</remarks>
    /// <param name="url">
    /// Where to listen: <c>http://localhost:8080</c>, for this machine alone; <c>http://*:8080</c>, for all that reach it; or one of its addresses, <c>http://10.0.0.1:8080</c>, <c>http://[::1]:8080</c>. Without a port,
    /// it is 80.
    /// </param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is that of TLS, <c>https://</c>, which takes key exchanges and a certificate.</exception>
    public HttpServer Listen(string url) => Add(InClear(url), null, isHttp2: false);

    /// <summary>Adds an endpoint of HTTP/1.1 and HTTP/2 over TLS, by its URL.</summary>
    /// <param name="url">Where to listen, as <see cref="Listen(string)"/> takes it: <c>https://*</c>. Without a port, it is 443.</param>
    /// <param name="keyExchanges">Those that clients may have, as <see cref="Listen(IPEndPoint, TlsKeyExchanges, TlsCertificate[])"/> takes them: <c>TlsKeyExchanges.X25519MLKem768</c> is that of browsers.</param>
    /// <param name="certificates">Who the server is, as the same takes them.</param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is in clear; there is no key exchange, or no certificate; or the certificates do not go together.</exception>
    public HttpServer Listen(string url, TlsKeyExchanges keyExchanges, params TlsCertificate[] certificates) => Add(OverTls(url), Offer(keyExchanges, certificates), isHttp2: false);

    private static ListenUrl InClear(string url) => ListenUrl.Parse(url) is { IsHttps: false } where ? where
        : throw new ArgumentException($"'{url}' is that of TLS, which takes the key exchanges of its clients, and a certificate: Listen(\"{url}\", TlsKeyExchanges.X25519MLKem768, certificate).", nameof(url));

    private static ListenUrl OverTls(string url) => ListenUrl.Parse(url) is { IsHttps: true } where ? where
        : throw new ArgumentException($"'{url}' is in clear, and takes neither key exchanges nor certificates: https:// does.", nameof(url));

    private TlsOffer Offer(TlsKeyExchanges keyExchanges, TlsCertificate[] certificates) => TlsOffer.Of(keyExchanges, certificates, Cryptography);

    private HttpServer Add(ListenUrl where, TlsOffer? tls, bool isHttp2, bool isProxied = false)
    {
        for (int i = 0; i < where.Addresses.Length; i++)
            Add(new Endpoint(where.Addresses[i], tls, isHttp2) { MayBeMissing = i > 0, IsProxied = isProxied });
        return this;
    }

    /// <summary>
    /// Adds an endpoint for a proxy or a load balancer that carries TCP, and says as each connection begins whose it is: by the PROXY protocol of HAProxy, in either version. <see cref="Exchange.Client"/> is the client
    /// then, and not that proxy, and the connections of one client are counted together (<see cref="HttpServerLimits.MaxConcurrentConnectionsPerAddress"/>).
    /// </summary>
    /// <remarks>
    /// It is for such proxies alone: a connection of another than <see cref="HttpServerOptions.TrustedProxies"/> is closed, and so is one that does not begin with that protocol. What asks the server directly, as what looks
    /// whether it is well, is to do it at another endpoint. HTTP/3 is not beside this one: it does not come over TCP.
    /// </remarks>
    /// <param name="url">Where to listen, as <see cref="Listen(string)"/> takes it: <c>http://*:8080</c>.</param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is that of TLS, which takes key exchanges and a certificate.</exception>
    /// <exception cref="InvalidOperationException">The server was told of no proxy to trust.</exception>
    public HttpServer ListenProxyProtocol(string url)
    {
        ThrowUnlessProxied();
        return Add(InClear(url), null, isHttp2: false, isProxied: true);
    }

    /// <summary>The same, for a proxy that carries the TLS of its clients as it is.</summary>
    /// <inheritdoc cref="ListenProxyProtocol(string)"/>
    /// <param name="url">Where to listen: <c>https://*</c>.</param>
    /// <param name="keyExchanges">Those that clients may have, as <see cref="Listen(IPEndPoint, TlsKeyExchanges, TlsCertificate[])"/> takes them.</param>
    /// <param name="certificates">Who the server is, as the same takes them.</param>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is in clear; there is no key exchange, or no certificate; or the certificates do not go together.</exception>
    public HttpServer ListenProxyProtocol(string url, TlsKeyExchanges keyExchanges, params TlsCertificate[] certificates)
    {
        ThrowUnlessProxied();
        return Add(OverTls(url), Offer(keyExchanges, certificates), isHttp2: false, isProxied: true);
    }

    /// <inheritdoc cref="ListenProxyProtocol(string)"/>
    /// <param name="address">Where to listen.</param>
    public HttpServer ListenProxyProtocol(IPEndPoint address)
    {
        ThrowUnlessProxied();
        return Add(new Endpoint(address, null, isHttp2: false) { IsProxied = true });
    }

    /// <inheritdoc cref="ListenProxyProtocol(string, TlsKeyExchanges, TlsCertificate[])"/>
    /// <param name="address">Where to listen.</param>
    /// <param name="keyExchanges">Those that clients may have.</param>
    /// <param name="certificates">Who the server is.</param>
    public HttpServer ListenProxyProtocol(IPEndPoint address, TlsKeyExchanges keyExchanges, params TlsCertificate[] certificates)
    {
        ThrowUnlessProxied();
        return Add(new Endpoint(address, Offer(keyExchanges, certificates), isHttp2: false) { IsProxied = true });
    }

    private void ThrowUnlessProxied()
    {
        if (_proxies is null)
            throw new InvalidOperationException("The proxies that speak the PROXY protocol are to be named (HttpServerOptions.TrustedProxies): any client could name another address than its own.");
    }

    /// <summary>Adds an endpoint of HTTP/1.1 and HTTP/2 in clear: a client begins to speak the one or the other.</summary>
    /// <param name="address">Where to listen. Port 0 takes a free one, that <see cref="Addresses"/> tells. IPv6's "any" address takes IPv4 too.</param>
    /// <returns>This server.</returns>
    public HttpServer Listen(IPEndPoint address) => Add(new Endpoint(address, null, isHttp2: false));

    /// <summary>Adds an endpoint of HTTP/1.1 and HTTP/2 over TLS, where a client chooses among the versions that this offers.</summary>
    /// <param name="address">Where to listen, as <see cref="Listen(IPEndPoint)"/> takes it.</param>
    /// <param name="keyExchanges">
    /// Those that clients may have, one or several: <c>TlsKeyExchanges.MLKem1024 | TlsKeyExchanges.X25519MLKem768</c>. A client gets the best that it has, and is refused if it has none. There is no other way to say it, for this is
    /// what keeps closed all that is said here.
    /// </param>
    /// <param name="certificates">
    /// A certificate, or several, of any hosts and of any kinds (<see cref="TlsCertificate"/>). A client gets one of the host that it asks for, and of those the one that signs best, by what it takes: ML-DSA-87 before
    /// ECDSA P-384, and that before RSA. The first of a kind is for the clients that name no host, or one that no certificate is of. The server renews them as their files change.
    /// </param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">
    /// There is no key exchange, or no certificate; no client would get one of the certificates, for those before it are of all its hosts; or they do not offer the same versions of HTTP.
    /// </exception>
    public HttpServer Listen(IPEndPoint address, TlsKeyExchanges keyExchanges, params TlsCertificate[] certificates) => Add(new Endpoint(address, Offer(keyExchanges, certificates), isHttp2: false));

    /// <summary>Adds an endpoint of HTTP/2 in clear, and of nothing else: that of <see cref="Listen(IPEndPoint)"/> has HTTP/1.1 too.</summary>
    /// <param name="address">Where to listen.</param>
    /// <returns>This server.</returns>
    public HttpServer ListenHttp2(IPEndPoint address) => Add(new Endpoint(address, null, isHttp2: true));

    /// <summary>Adds an endpoint of HTTP/2 in clear, by its URL.</summary>
    /// <param name="url">Where to listen, as <see cref="Listen(string)"/> takes it: <c>http://localhost:8081</c>.</param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is not in clear.</exception>
    public HttpServer ListenHttp2(string url)
    {
        ListenUrl where = ListenUrl.Parse(url);
        return where.IsHttps ? throw new ArgumentException($"'{url}' is not in clear: over TLS, clients choose HTTP/2 themselves.", nameof(url)) : Add(where, null, isHttp2: true);
    }

    /// <summary>What listens to HTTP/3 at each address of TLS, and under which port clients are told of it, when that is not the one that is listened to.</summary>
    private sealed record Http3Beside(Func<IPEndPoint, TlsOffer, ListenerContext, ServerListener> Listens, int? AnnouncedPort);

    /// <summary>Has another library serve HTTP/3 beside each endpoint of TLS, at the same address, and its clients told so.</summary>
    /// <param name="listens">Begins to listen at an address, for an offer of <c>h3</c>.</param>
    /// <param name="announcedPort">The port that clients are told, when it is not the one that is listened to.</param>
    internal HttpServer UseHttp3(Func<IPEndPoint, TlsOffer, ListenerContext, ServerListener> listens, int? announcedPort)
    {
        lock (_hold)
        {
            ThrowIfStarted();
            _http3 = new Http3Beside(listens, announcedPort);
        }

        return this;
    }

    /// <summary>By whose algorithms its TLS is made.</summary>
    internal TlsCryptography Cryptography => _options.Cryptography ?? TlsCryptography.OfSystem;

    /// <summary>Adds an endpoint that another library listens to: HTTP/3 comes over UDP, that this one does not know.</summary>
    /// <param name="address">Where to listen.</param>
    /// <param name="tls">What its clients may agree on.</param>
    /// <param name="listens">Begins to listen, once the server starts.</param>
    internal HttpServer Listen(IPEndPoint address, TlsOffer tls, Func<ListenerContext, ServerListener> listens) =>
        Add(new Endpoint(address, tls, isHttp2: false, listens));

    private HttpServer Add(Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint.Address, "address");
        lock (_hold)
        {
            ThrowIfStarted();
            endpoint.Observer = new Observer(_options, endpoint.Tls is not null, _journal);
            _endpoints.Add(endpoint);
        }

        return this;
    }

    private void ThrowIfStarted()
    {
        if (_timer is not null || _stopped is not null)
            throw new InvalidOperationException("The server has started.");
    }

    /// <summary>Where the server listens, in the order the endpoints were added, <c>localhost</c> being two; and then where HTTP/3 is beside them. Empty until it starts.</summary>
    public IReadOnlyList<IPEndPoint> Addresses { get; private set; } = [];

    /// <summary>The connections that are open now.</summary>
    public int ConnectionCount => _connections.Count;

    // ---- Listening ------------------------------------------------------------------------------------------

    /// <summary>Listens. Requests are served from here on.</summary>
    /// <exception cref="SocketException">An address cannot be listened to: the server listens to none.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// A key exchange that one takes is not to be had here (<see cref="TlsCryptography.Supports"/>), or io_uring is asked for and is not to be had: the same.
    /// </exception>
    public void Start()
    {
        lock (_hold)
        {
            ThrowIfStarted();
            if (_endpoints.Count == 0)
                throw new InvalidOperationException("The server has nowhere to listen.");
            if (_http3 is not null && (_endpoints.Exists(static e => e.Listens is not null) || !_endpoints.Exists(static e => e.Tls is not null && !e.IsProxied)))
                throw new InvalidOperationException("HTTP/3 goes beside endpoints of TLS that clients reach themselves: there is none, or it was given one of its own already.");
            foreach (Endpoint endpoint in _endpoints)
                endpoint.Tls?.ThrowUnlessSupported();
            RingTransport? rings = RingsToUse();
            var context = new ListenerContext(_options, rings, _stopping.Token, Tell, (refusal, client) => _endpoints[0].Observer.HandshakeFailed(refusal, client));
            List<(ServerListener Listener, Endpoint Endpoint)> listeners = [], http3 = [];
            try
            {
                foreach (Endpoint endpoint in _endpoints)
                {
                    try
                    {
                        ListenTo(endpoint, context, listeners, http3);
                    }
                    catch (SocketException e) when (endpoint.MayBeMissing && e.SocketErrorCode == SocketError.AddressNotAvailable)
                    {
                    }
                }
            }
            catch
            {
                foreach ((ServerListener listener, _) in listeners.Concat(http3))
                    Forsake(listener);
                throw;
            }

            HeldBytes.Limit(_options.Limits.MaxTotalBufferSize);
            IsOnRings = rings is not null;
            _listeners = [.. listeners, .. http3];
            _certificates = [.. _endpoints.SelectMany(static e => e.Tls?.Certificates ?? []).Distinct()];
            Addresses = [.. _listeners.Select(static l => l.Listener.Address)];
            _router.Close();
            _timer = new Timer(static s => ((HttpServer)s!).Look(), this, 1000, 1000);
            _accepting = [.. _listeners.Select(l => Task.Run(() => TellAsync(() => new(AcceptAsync(l.Listener, l.Endpoint)))))];
            TellStart();
        }
    }

    private void TellStart()
    {
        if (OperatingSystem.IsLinux() && !IsOnRings && _options.Transport == HttpTransport.Automatic) // no other system has any
            _journal.HasNoRings();
        foreach ((ServerListener listener, Endpoint endpoint) in _listeners)
        {
            string protocols = endpoint.Tls is not { } tls ? endpoint.IsHttp2 ? "HTTP/2" : "HTTP/1.1, HTTP/2"
                : string.Join(", ", tls.Protocols.Reverse().Select(static p => p.AsSpan().SequenceEqual("h2"u8) ? "HTTP/2" : p.AsSpan().SequenceEqual("h3"u8) ? "HTTP/3" : "HTTP/1.1"))
                    + $", TLS by {string.Join(" or ", tls.Groups.Select(static g => g.Name))}, certificate of {string.Join(" or ", tls.Signatures.Select(static s => s.Name))}";
            _journal.Listening($"{(endpoint.Tls is null ? "http" : "https")}://{listener.Address}", endpoint.IsProxied ? protocols + ", PROXY protocol" : protocols);
        }

        LookAtCertificates();
    }

    private void LookAtCertificates()
    {
        foreach (TlsCertificate one in _certificates)
        {
            if (!one.IsToBeRenewed())
                continue;
            if (one.IsOver)
                _journal.IsOver(one.File, one.NotAfter);
            else
                _journal.ComesToItsEnd(one.File, one.NotAfter);
        }
    }

    /// <summary>Nobody waits for its connections: it refuses them, and its address is free again once this returns, for whoever tries once more.</summary>
    private void Forsake(ServerListener listener)
    {
        const int Most = 5; // seconds
        try
        {
            if (!listener.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(Most)))
                Tell(new TimeoutException($"The server did not start, and still listens at {listener.Address} after {Most} seconds."));
        }
        catch (Exception e)
        {
            Tell((e as AggregateException)?.InnerException ?? e); // and not thrown: why the server does not start is for its caller to know, and the others are to be free too
        }
    }

    /// <summary>Listens to an endpoint, and to HTTP/3 beside it.</summary>
    private void ListenTo(Endpoint endpoint, ListenerContext context, List<(ServerListener, Endpoint)> listeners, List<(ServerListener, Endpoint)> http3)
    {
        const int MostTries = 10;
        for (int tries = 1; ; tries++)
        {
            ServerListener listener = endpoint.Listens is not null
                ? endpoint.Listens(context)
                : OperatingSystem.IsLinux() && context.Rings is not null
                ? new RingListener(context.Rings.Listen(endpoint.Address), _options.HandlersMayBlock, _stopping.Token)
                : new SocketListener(endpoint.Address, _options.Backlog, _stopping.Token, Tell);
            if (_http3 is not null && endpoint.Tls is not null && !endpoint.IsProxied)
            {
                try
                {
                    var address = new IPEndPoint(endpoint.Address.Address, listener.Address.Port);
                    var beside = new Endpoint(address, TlsOffer.Of(endpoint.Tls.KeyExchanges, endpoint.Tls.Certificates, endpoint.Tls.Cryptography, "h3"u8.ToArray()), isHttp2: false) { Observer = endpoint.Observer };
                    http3.Add((_http3.Listens(address, beside.Tls!, context), beside));
                    endpoint.Announces = Encoding.ASCII.GetBytes($"h3=\":{_http3.AnnouncedPort ?? address.Port}\"");
                }
                catch (SocketException e) when (endpoint.Address.Port == 0 && (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) && tries < MostTries)
                {
                    Forsake(listener); // the port that the system chose is free for TCP, and not for UDP, or kept by Windows for something else: it chooses again
                    continue;
                }
                catch
                {
                    Forsake(listener);
                    throw;
                }
            }

            listeners.Add((listener, endpoint));
            return;
        }
    }

    /// <summary>Whether the connections are io_uring's (<see cref="HttpServerOptions.Transport"/>). Known once the server has started.</summary>
    public bool IsOnRings { get; private set; }

    private RingTransport? RingsToUse() =>
        _options.Transport == HttpTransport.Sockets || (_options.Transport == HttpTransport.Automatic && !(OperatingSystem.IsLinux() && RingTransport.IsAvailable())) ? null
        : !OperatingSystem.IsLinux() ? throw new PlatformNotSupportedException("io_uring is of Linux alone: on this system the connections are those of .NET's sockets.")
        : new RingTransport(new RingTransportOptions
        {
            Backlog = _options.Backlog,
            MaxReadBufferSize = SocketListener.MostUnread,
            MaxUnsentSize = SocketListener.MostUnsent,
            ResumeOnThreadPool = _options.HandlersMayBlock,
            CloseTimeout = null, // its connections are looked at as they end too (ServerConnection.Tick)
            Failed = Tell,
        });

    /// <summary>It may go on on a ring that accepts: each connection is handed to the thread pool, and goes to its own ring as soon as it waits.</summary>
    private async Task AcceptAsync(ServerListener listener, Endpoint endpoint)
    {
        while (await listener.AcceptAsync().ConfigureAwait(false) is { } connection)
        {
            Observer.Refusal? refusal = Interlocked.Increment(ref _open) - 1 > _options.Limits.MaxConcurrentConnections ? Observer.Refusal.TooMany
                : endpoint.IsProxied ? connection.Client is not { } proxy ? Observer.Refusal.HasLeft : _proxies!.Has(proxy.Address) ? null : Observer.Refusal.NoProxy
                : HasPlace(connection) ? null : Observer.Refusal.TooManyOfAddress;
            if (refusal is { } why)
            {
                endpoint.Observer.Refused(why, connection.Client);
                connection.Refuse(Tell);
                Release();
                continue;
            }

            connection.Observer = endpoint.Observer;
            connection.Limits = _options.Limits;
            connection.CompressesResponses = _options.CompressesResponses;
            connection.Announces = endpoint.Announces;
            endpoint.Observer.Opened();
            _connections[connection] = endpoint;
            ThreadPool.UnsafeQueueUserWorkItem(static c => _ = c.Server.ServeAsync(c.Connection, c.Endpoint), (Server: this, Connection: connection, Endpoint: endpoint), preferLocal: false);
        }
    }

    /// <summary>Whether the address of its client may have one more. A proxy may: it has those of many clients.</summary>
    private bool HasPlace(ServerConnection connection)
    {
        if ((_clients is null && _proxies is null) || connection.Client is not { } client)
            return true;
        if (_proxies is not null && _proxies.Has(client.Address))
            connection.Proxies = _proxies;
        if (_clients is null || connection.Proxies is not null)
            return true;
        ulong key = ClientCounts.KeyOf(client.Address);
        if (!_clients.TryAdd(key))
            return false;
        connection.CountsFor = key;
        return true;
    }

    /// <summary>Has the proxy say whose connection it is, and whether that one may have it. What it says of nobody is its own, or of somebody that it cannot name: nothing is counted, and nothing that comes is believed.</summary>
    private async ValueTask<bool> IsLetInAsync(ByteConnection connection, Endpoint endpoint)
    {
        switch (await connection.ReadProxyHeaderAsync().ConfigureAwait(false))
        {
            case ProxyHeader.Answer.Whole when connection.Proxied is null || HasPlace(connection):
                return true;
            case ProxyHeader.Answer.Whole:
                endpoint.Observer.Refused(Observer.Refusal.TooManyOfAddress, connection.Client);
                return false;
            case ProxyHeader.Answer.Wrong:
                endpoint.Observer.Refused(Observer.Refusal.NoHeader, connection.Client);
                return false;
            default:
                return false; // it is over
        }
    }

    private async Task ServeAsync(ServerConnection connection, Endpoint endpoint)
    {
        try
        {
            if (!endpoint.IsProxied || await IsLetInAsync((ByteConnection)connection, endpoint).ConfigureAwait(false))
                await connection.ServeAsync(_router, endpoint.Tls, endpoint.IsHttp2).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (e != connection.Told)
                endpoint.Observer.Tell(e, null, connection.Client);
        }

        try
        {
            await connection.EndAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            endpoint.Observer.Tell(e, null, connection.Client);
        }

        endpoint.Observer.Closed();
        _connections.TryRemove(connection, out _);
        if (connection.CountsFor is { } key)
            _clients!.Remove(key);
        Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _open) == 0)
            _over.TrySetResult();
    }

    /// <summary>What is of no connection.</summary>
    private void Tell(Exception e) => _journal.Failed(e, null, null);

    /// <summary>The same of what a task throws, which keeps nothing else from being done.</summary>
    private async Task TellAsync(Func<ValueTask> task)
    {
        try
        {
            await task().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Tell(e);
        }
    }

    /// <summary>Once a second: one timer for all the connections.</summary>
    private void Look()
    {
        if (Interlocked.Exchange(ref _isLooking, 1) != 0)
            return; // so many that a second was not enough
        try
        {
            if (++_looks % SecondsBetweenFiles == 0 && _certificates.Length > 0 && Interlocked.Exchange(ref _isFollowing, 1) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static s => s.FollowCertificates(), this, preferLocal: false); // a disk may take its time, and the connections do not wait for it
            _journal.TellCounts();
            foreach (KeyValuePair<ServerConnection, Endpoint> one in _connections)
            {
                try
                {
                    one.Key.Tick();
                }
                catch (Exception e)
                {
                    Tell(e);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _isLooking, 0);
        }
    }

    /// <summary>How often the files of the certificates are looked at. What has changed is read at the second look.</summary>
    internal uint SecondsBetweenFiles { get; init; } = 10;

    /// <summary>Renews the certificates whose files have changed.</summary>
    private void FollowCertificates()
    {
        foreach (TlsCertificate one in _certificates)
        {
            try
            {
                if (one.Follow())
                    _journal.Renewed(one.File, one.NotAfter);
            }
            catch (Exception e)
            {
                _journal.NotRenewed(one.File, one.NotAfter, e);
            }
        }

        LookAtCertificates();
        Volatile.Write(ref _isFollowing, 0);
    }

    // ---- Stopping -------------------------------------------------------------------------------------------

    /// <summary>
    /// Stops: nothing more is accepted, the connections that wait for a request end, and those that serve one end after it. What still runs after
    /// <see cref="HttpServerOptions.ShutdownTimeout"/> is cut.
    /// </summary>
    /// <param name="cancellationToken">Cuts at once what still runs.</param>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_hold)
            return _stopped ??= _timer is null ? Task.CompletedTask : Task.Run(() => StopOnceAsync(cancellationToken), CancellationToken.None);
    }

    private async Task StopOnceAsync(CancellationToken cancellationToken)
    {
        _journal.Stopping(ConnectionCount);
        foreach ((ServerListener listener, _) in _listeners)
            await TellAsync(listener.UnbindAsync).ConfigureAwait(false);
        await Task.WhenAll(_accepting).ConfigureAwait(false);
        foreach ((ServerListener listener, _) in _listeners)
            await TellAsync(listener.DisposeAsync).ConfigureAwait(false);
        _stopping.Cancel();
        Look(); // those that wait for a request end now, and not at the next second
        Release();
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(_options.ShutdownTimeout);
        try
        {
            await _over.Task.WaitAsync(late.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _journal.CutToStop(ConnectionCount);
            foreach (KeyValuePair<ServerConnection, Endpoint> one in _connections)
                one.Key.Cut(CutReasons.ServerStops);
            await Task.WhenAny(_over.Task, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false); // a handler that never ends is left behind
        }

        await _timer!.DisposeAsync().ConfigureAwait(false);
        HeldBytes.Forget(_options.Limits.MaxTotalBufferSize);
        _journal.TellCounts(isLast: true);
        _journal.Stopped();
    }

    // ---- Without a network ------------------------------------------------------------------------------------

    /// <summary>
    /// A client of this server that is in the same process, for the tests of an application: it asks the routes as a client from elsewhere would, through all of HTTP, and there is neither a port nor a network. The server
    /// need not have started. Its address is <c>http://localhost</c>, so that a path is enough: <c>await client.GetStringAsync("/users/1")</c>.
    /// </summary>
    /// <remarks>
    /// It keeps cookies, those that are <see cref="CookieOptions.Secure"/> too, as a browser does of <c>localhost</c>; and it follows no redirection, for a test to see where one leads. It speaks HTTP/1.1, or HTTP/2 when a request asks
    /// for that version and no other. A slow request has all the time that it wants: the limits of time are not looked at. No route may be added once it has asked for something.
    /// </remarks>
    /// <returns>The client, whose connections end when it is disposed.</returns>
    public HttpClient CreateClient() => new(new MemoryClient(_router, _options)) { BaseAddress = new Uri("http://localhost") };

    /// <summary>Listens to a URL, and runs as <see cref="RunAsync()"/> does.</summary>
    /// <param name="url">Where to listen, in clear, as <see cref="Listen(string)"/> takes it: <c>http://localhost:8080</c>.</param>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is not in clear.</exception>
    public Task RunAsync(string url) => Listen(url).RunAsync();

    /// <summary>Starts, serves until the process is asked to end (Ctrl+C, SIGTERM), then stops as <see cref="StopAsync"/> does.</summary>
    public Task RunAsync() => RunAsync(CancellationToken.None);

    /// <inheritdoc cref="RunAsync()"/>
    /// <param name="cancellationToken">Asks it to stop as well.</param>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ask(PosixSignalContext signal)
        {
            signal.Cancel = true; // the process ends once the server has stopped
            asked.TrySetResult();
        }

        using PosixSignalRegistration interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, Ask), terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Ask);
        await using CancellationTokenRegistration cancelled = cancellationToken.UnsafeRegister(static a => ((TaskCompletionSource)a!).TrySetResult(), asked);
        Start();
        await asked.Task.ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Stops at once: the requests that run are cut, unless <see cref="StopAsync"/> has let them end.</summary>
    public ValueTask DisposeAsync() => new(StopAsync(new CancellationToken(canceled: true)));
}
