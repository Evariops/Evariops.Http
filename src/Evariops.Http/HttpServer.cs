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
    private sealed class Endpoint(IPEndPoint address, TlsOffer? tls, bool isHttp2, TlsCertificate? http3 = null)
    {
        public readonly IPEndPoint Address = address;
        public readonly TlsOffer? Tls = tls;
        public readonly bool IsHttp2 = isHttp2;
        public readonly TlsCertificate? Http3 = http3;
    }

    private readonly Router _router;
    private readonly HttpServerOptions _options;
    private readonly List<Endpoint> _endpoints = [];
    private readonly Lock _hold = new(); // of what follows, up to the connections
    private ServerListener[] _listeners = [];
    private Task[] _accepting = [];
    private Timer? _timer;
    private Task? _stopped;

    private readonly ConcurrentDictionary<ServerConnection, Endpoint> _connections = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _open = 1; // the connections, and the server itself until it stops
    private int _isLooking;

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
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.StopTimeout, TimeSpan.Zero, nameof(options));
    }

    /// <summary>Adds an endpoint of HTTP/1.1 in clear, or of TLS, over which each client chooses among the versions that this offers.</summary>
    /// <param name="address">Where to listen. Port 0 takes a free one, that <see cref="Addresses"/> tells. IPv6's "any" address takes IPv4 too.</param>
    /// <param name="tls">
    /// For TLS, a certificate, whose profile clients are to have (<see cref="TlsProfile"/>); or one for each profile, and then a client that has the strict one gets it, and the
    /// others the other. None: in clear.
    /// </param>
    /// <returns>This server.</returns>
    /// <exception cref="ArgumentException">Two certificates are of one profile, or they do not offer the same versions of HTTP.</exception>
    public HttpServer Listen(IPEndPoint address, params TlsCertificate[] tls)
    {
        ArgumentNullException.ThrowIfNull(tls);
        return Add(new Endpoint(address, tls.Length == 0 ? null : TlsOffer.Of(tls), isHttp2: false));
    }

    /// <summary>Adds an endpoint of HTTP/2 in clear, for clients that speak it from their first byte on.</summary>
    /// <param name="address">Where to listen.</param>
    /// <returns>This server.</returns>
    public HttpServer ListenHttp2(IPEndPoint address) => Add(new Endpoint(address, null, isHttp2: true));

    /// <summary>
    /// Adds an endpoint of HTTP/3, over UDP. It needs <see cref="IsHttp3Supported"/>. Browsers come to it once a response over TLS has told them where it is,
    /// by a field that is the handler's to add: <c>alt-svc: h3=":443"</c>.
    /// </summary>
    /// <param name="address">Where to listen: the port of an endpoint of TLS may be taken again, since that one is of TCP.</param>
    /// <param name="tls">
    /// The certificate, of <see cref="TlsProfile.Web"/>. The versions of HTTP that it offers are those of its other endpoints, and not of this one. The TLS of HTTP/3 is that of
    /// libmsquic for now, which agrees on more than the profile has.
    /// </param>
    /// <returns>This server.</returns>
    /// <exception cref="NotSupportedException">The certificate is of <see cref="TlsProfile.Strict"/>, that libmsquic would not hold to.</exception>
    public HttpServer ListenHttp3(IPEndPoint address, TlsCertificate tls)
    {
        ArgumentNullException.ThrowIfNull(tls);
        if (tls.Profile == TlsProfile.Strict)
            throw new NotSupportedException("HTTP/3 has the TLS of libmsquic for now, which agrees on more than the strict profile lets: it takes a certificate of the web profile.");
        return Add(new Endpoint(address, null, isHttp2: false, http3: tls));
    }

    /// <summary>
    /// Whether this process can listen to HTTP/3. QUIC comes from the native library libmsquic, that .NET does not bring: Microsoft has packages of it for most
    /// distributions.
    /// </summary>
    public static bool IsHttp3Supported => System.Net.Quic.QuicListener.IsSupported;

    private HttpServer Add(Endpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint.Address, "address");
        lock (_hold)
        {
            if (_timer is not null || _stopped is not null)
                throw new InvalidOperationException("The server has started.");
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
    /// One is of HTTP/3, or of a profile of TLS, which is not supported here (<see cref="IsHttp3Supported"/>, <see cref="TlsProfile.IsSupported"/>): the same.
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
            var listeners = new List<ServerListener>();
            try
            {
                foreach (Endpoint endpoint in _endpoints)
                {
                    listeners.Add(endpoint.Http3 is not null
                        ? new QuicEndpoint(endpoint.Address, _options.Backlog, endpoint.Http3, _stopping.Token)
                        : rings is not null
                        ? new RingListener(rings.Listen(endpoint.Address), _stopping.Token)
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
            MaxReadBufferSize = 256 * 1024, // and not 1 MiB: what a client that sends faster than it is served makes the server hold
            ResumeOnThreadPool = _options.HandlersMayBlock,
            Failed = Tell,
        });

    /// <summary>It may go on on a ring that accepts: each connection is handed to the thread pool, and goes to its own ring as soon as it waits.</summary>
    private async Task AcceptAsync(ServerListener listener, Endpoint endpoint)
    {
        while (await listener.AcceptAsync().ConfigureAwait(false) is { } connection)
        {
            if (Interlocked.Increment(ref _open) - 1 > _options.MaxConnections)
            {
                connection.Refuse();
                Release();
                continue;
            }

            _connections[connection] = endpoint;
            ThreadPool.UnsafeQueueUserWorkItem(static c => _ = c.Server.ServeAsync(c.Connection, c.Endpoint), (Server: this, Connection: connection, Endpoint: endpoint), preferLocal: false);
        }
    }

    private async Task ServeAsync(ServerConnection connection, Endpoint endpoint)
    {
        try
        {
            await connection.ServeAsync(_router, endpoint.Tls, endpoint.IsHttp2).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Tell(e);
        }

        try
        {
            await connection.EndAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Tell(e);
        }

        _connections.TryRemove(connection, out _);
        Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _open) == 0)
            _over.TrySetResult();
    }

    private void Tell(Exception e)
    {
        try
        {
            _options.Failed?.Invoke(e);
        }
        catch (Exception)
        {
            // Whoever is told of a failure does not bring the server down with another
        }
    }

    /// <summary>Once a second: one timer for all the connections.</summary>
    private void Look()
    {
        if (Interlocked.Exchange(ref _isLooking, 1) != 0)
            return; // so many that a second was not enough
        try
        {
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
                one.Key.Abort("The server stops.");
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
