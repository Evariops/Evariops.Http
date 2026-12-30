using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http;

/// <summary>An HTTP server: it listens, serves each connection with its router, watches over all of them once a second, and stops without cutting a request.</summary>
public sealed class HttpServer : IAsyncDisposable
{
    private sealed class Endpoint(IPEndPoint address, TlsOffer? tls, bool isHttp2, Func<ListenerContext, ServerListener>? listens = null)
    {
        public readonly IPEndPoint Address = address;
        public readonly TlsOffer? Tls = tls;
        public readonly bool IsHttp2 = isHttp2;
        public readonly Func<ListenerContext, ServerListener>? Listens = listens;

        /// <summary>Who is told of its connections.</summary>
        public Observer Observer = Observer.None;
    }

    private readonly Router _router;
    private readonly HttpServerOptions _options;
    private readonly List<Endpoint> _endpoints = [];
    private readonly Lock _hold = new(); // of what follows, up to the connections
    private ServerListener[] _listeners = [];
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

    /// <summary>Makes a server that does not listen yet.</summary>
    /// <param name="router">What serves the requests. Routes are not to be added once the server has started.</param>
    /// <param name="options">Its settings, when the defaults will not do.</param>
    public HttpServer(Router router, HttpServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        _router = router;
        _options = options ?? new HttpServerOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxConnections, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.Backlog, nameof(options));
        int ofOne = _options.MaxConnectionsPerAddress ?? _options.MaxConnections - _options.MaxConnections / 4;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ofOne, nameof(options));
        if (ofOne < _options.MaxConnections)
            _clients = new ClientCounts(ofOne);
        ArgumentNullException.ThrowIfNull(_options.TrustedProxies, nameof(options));
        if (_options.TrustedProxies.Count > 0)
            _proxies = new TrustedProxies(_options.TrustedProxies);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.StopTimeout, TimeSpan.Zero, nameof(options));
    }

    /// <summary>Adds an endpoint of HTTP/1.1 in clear, or of TLS, over which each client chooses among the versions that this offers.</summary>
    /// <param name="address">Where to listen. Port 0 takes a free one, that <see cref="Addresses"/> tells. IPv6's "any" address takes IPv4 too.</param>
    /// <param name="tls">
    /// For TLS, a certificate, whose profile clients are to have (<see cref="TlsProfile"/>); or several, of either profile and of any hosts. A client gets one of the host that it asks for, and of those the strict one
    /// if it has that profile. The first of a profile is for the clients that name no host, or one that no certificate is of. The server renews them as their files change (<see cref="TlsCertificate"/>). None: in clear.
    /// </param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">No client would get one of the certificates, for those before it are of all its hosts, or they do not offer the same versions of HTTP.</exception>
    public HttpServer Listen(IPEndPoint address, params TlsCertificate[] tls)
    {
        ArgumentNullException.ThrowIfNull(tls);
        return Add(new Endpoint(address, tls.Length == 0 ? null : TlsOffer.Of(tls), isHttp2: false));
    }

    /// <summary>Adds an endpoint of HTTP/2 in clear, for clients that speak it from their first byte on.</summary>
    /// <param name="address">Where to listen.</param>
    /// <returns>This server.</returns>
    public HttpServer ListenHttp2(IPEndPoint address) => Add(new Endpoint(address, null, isHttp2: true));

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
            if (_timer is not null || _stopped is not null)
                throw new InvalidOperationException("The server has started.");
            endpoint.Observer = new Observer(_options, endpoint.Tls is not null);
            _endpoints.Add(endpoint);
        }

        return this;
    }

    /// <summary>Where the server listens, in the order the endpoints were added. Empty until it starts.</summary>
    public IReadOnlyList<IPEndPoint> Addresses { get; private set; } = [];

    /// <summary>The connections that are open now.</summary>
    public int ConnectionCount => _connections.Count;

    // ---- Listening ------------------------------------------------------------------------------------------

    /// <summary>Listens. Requests are served from here on.</summary>
    /// <exception cref="SocketException">An address cannot be listened to: the server listens to none.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// One is of a profile of TLS that is not supported here (<see cref="TlsProfile.IsSupported"/>): the same.
    /// </exception>
    public void Start()
    {
        lock (_hold)
        {
            if (_timer is not null || _stopped is not null)
                throw new InvalidOperationException("The server has started.");
            if (_endpoints.Count == 0)
                throw new InvalidOperationException("The server has nowhere to listen.");
            foreach (Endpoint endpoint in _endpoints)
                endpoint.Tls?.ThrowUnlessSupported();
            RingTransport? rings = RingsToUse();
            var context = new ListenerContext(_options, rings, _stopping.Token, Tell);
            var listeners = new List<ServerListener>();
            try
            {
                foreach (Endpoint endpoint in _endpoints)
                {
                    listeners.Add(endpoint.Listens is not null
                        ? endpoint.Listens(context)
                        : rings is not null
                        ? new RingListener(rings.Listen(endpoint.Address), _options.HandlersMayBlock, _stopping.Token)
                        : new SocketListener(endpoint.Address, _options.Backlog, _stopping.Token, Tell));
                }
            }
            catch
            {
                foreach (ServerListener listener in listeners)
                    _ = listener.DisposeAsync().AsTask(); // nobody waits for its connections: it refuses them
                throw;
            }

            IsOnRings = rings is not null;
            _listeners = [.. listeners];
            _certificates = [.. _endpoints.SelectMany(static e => e.Tls?.Certificates ?? []).Distinct()];
            Addresses = [.. listeners.Select(static l => l.Address)];
            _timer = new Timer(static s => ((HttpServer)s!).Look(), this, 1000, 1000);
            _accepting = [.. listeners.Zip(_endpoints, (listener, endpoint) => Task.Run(() => AcceptAsync(listener, endpoint)))];
        }
    }

    /// <summary>Whether the connections are io_uring's (<see cref="HttpServerOptions.Transport"/>). Known once the server has started.</summary>
    public bool IsOnRings { get; private set; }

    private RingTransport? RingsToUse() =>
        _options.Transport == HttpTransport.Sockets || (_options.Transport == HttpTransport.Automatic && !RingTransport.IsAvailable()) ? null
        : new RingTransport(new RingTransportOptions
        {
            Backlog = _options.Backlog,
            MaxReadBufferSize = SocketListener.MostUnread,
            MaxUnsentSize = SocketListener.MostUnsent,
            ResumeOnThreadPool = _options.HandlersMayBlock,
            Failed = Tell,
        });

    /// <summary>It may go on on a ring that accepts: each connection is handed to the thread pool, and goes to its own ring as soon as it waits.</summary>
    private async Task AcceptAsync(ServerListener listener, Endpoint endpoint)
    {
        while (await listener.AcceptAsync().ConfigureAwait(false) is { } connection)
        {
            bool isOneOfTooMany = Interlocked.Increment(ref _open) - 1 > _options.MaxConnections;
            if (isOneOfTooMany || !HasPlace(connection))
            {
                endpoint.Observer.Refused(isOfAddress: !isOneOfTooMany);
                connection.Refuse();
                Release();
                continue;
            }

            connection.Observer = endpoint.Observer;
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

    private async Task ServeAsync(ServerConnection connection, Endpoint endpoint)
    {
        try
        {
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
    private void Tell(Exception e) => _endpoints[0].Observer.Tell(e, null, null);

    /// <summary>Once a second: one timer for all the connections.</summary>
    private void Look()
    {
        if (Interlocked.Exchange(ref _isLooking, 1) != 0)
            return; // so many that a second was not enough
        try
        {
            if (++_looks % SecondsBetweenFiles == 0 && _certificates.Length > 0 && Interlocked.Exchange(ref _isFollowing, 1) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static s => s.FollowCertificates(), this, preferLocal: false); // a disk may take its time, and the connections do not wait for it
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
                one.Follow();
            }
            catch (Exception e)
            {
                Tell(e);
            }
        }

        Volatile.Write(ref _isFollowing, 0);
    }

    // ---- Stopping -------------------------------------------------------------------------------------------

    /// <summary>
    /// Stops: nothing more is accepted, the connections that wait for a request end, and those that serve one end after it. What still runs after
    /// <see cref="HttpServerOptions.StopTimeout"/> is cut.
    /// </summary>
    /// <param name="cancellationToken">Cuts at once what still runs.</param>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_hold)
            return _stopped ??= _timer is null ? Task.CompletedTask : Task.Run(() => StopOnceAsync(cancellationToken), CancellationToken.None);
    }

    private async Task StopOnceAsync(CancellationToken cancellationToken)
    {
        foreach (ServerListener listener in _listeners)
            await listener.UnbindAsync().ConfigureAwait(false);
        await Task.WhenAll(_accepting).ConfigureAwait(false);
        foreach (ServerListener listener in _listeners)
            await listener.DisposeAsync().ConfigureAwait(false);
        _stopping.Cancel();
        Look(); // those that wait for a request end now, and not at the next second
        Release();
        using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        late.CancelAfter(_options.StopTimeout);
        try
        {
            await _over.Task.WaitAsync(late.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (KeyValuePair<ServerConnection, Endpoint> one in _connections)
                one.Key.Cut("The server stops.");
            await Task.WhenAny(_over.Task, Task.Delay(1000, CancellationToken.None)).ConfigureAwait(false); // a handler that never ends is left behind
        }

        await _timer!.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Starts, serves until the process is asked to end (Ctrl+C, SIGTERM), then stops as <see cref="StopAsync"/> does.</summary>
    /// <param name="cancellationToken">Asks it to stop as well.</param>
    public async Task RunAsync(CancellationToken cancellationToken = default)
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
