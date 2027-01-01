using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Network;

namespace Evariops.Http;

/// <summary>
/// An HTTP server: it serves each connection by its routes, watches over all of them once a second, and stops without cutting a request. Where it listens, and what else is to be said of it, is for its builder
/// (<see cref="CreateBuilder"/>).
/// </summary>
public sealed class HttpServer : IRoutes, IAsyncDisposable
{
    /// <summary>An address that it listens to.</summary>
    internal sealed class Endpoint(IPEndPoint address, TlsOffer? tls, bool isHttp2, Func<ListenerContext, ServerListener>? listens = null)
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
    private readonly Http3Beside? _http3;
    private volatile Phase _phase;
    private Endpoint[] _endpoints = []; // one more is another array
    private (ServerListener Listener, Endpoint Endpoint)[] _listeners = [];
    private Task[] _accepting = [];
    private TlsCertificate[] _certificates = [];
    private Timer? _timer;
    private TaskCompletionSource? _stopped; // for all those that have it stop
    private CancellationToken _cuts;        // of the first of them

    private readonly Roster<ServerConnection> _connections = new();
    private readonly ClientCounts? _clients; // null: an address may have them all
    private readonly TrustedProxies? _proxies;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _open = 1; // the connections, and the server itself until it stops
    private int _isLooking, _isFollowing;
    private uint _looks;

    /// <summary>Makes a server that has no route, and the settings that there are by default: <c>RunAsync("http://localhost:8080")</c> has it listen. For anything else there is <see cref="CreateBuilder"/>.</summary>
    public HttpServer()
        : this(new Router(), new HttpServerOptions(), http3: null)
    {
    }

    /// <summary>Begins a server that is to be told something: where it listens, its certificates, its settings.</summary>
    /// <returns>What it is told by, and made.</returns>
    public static HttpServerBuilder CreateBuilder() => new();

    /// <param name="router">What serves the requests.</param>
    /// <param name="options">Its settings, that nobody changes any more.</param>
    /// <param name="http3">What serves HTTP/3 beside its addresses of TLS, or null.</param>
    internal HttpServer(Router router, HttpServerOptions options, Http3Beside? http3)
    {
        _router = router;
        _options = options.Fix();
        _http3 = http3;
        _journal = new Journal(_options.Logger);
        int most = _options.Limits.MaxConcurrentConnections, ofOne = _options.Limits.MaxConcurrentConnectionsPerAddress ?? most - most / 4;
        if (ofOne < most)
            _clients = new ClientCounts(ofOne);
        if (_options.TrustedProxies.Count > 0)
            _proxies = new TrustedProxies(_options.TrustedProxies);
    }

    /// <summary>Where the server is. Who takes it from one of these to the next does what is to be done there, and nobody else.</summary>
    private enum Phase
    {
        Built,
        Starts,
        StartsToStop, // it was told to stop before it had started: who starts it has it stop
        Runs,
        Stops,
    }

    private bool TryGo(Phase from, Phase to) => Interlocked.CompareExchange(ref _phase, to, from) == from;

    void IRoutes.Add(Verb verb, string path, Handler handler) => ((IRoutes)_router).Add(verb, path, handler);

    /// <summary>One more address, for its builder.</summary>
    internal void Add(Endpoint endpoint)
    {
        endpoint.Observer = new Observer(_options, endpoint.Tls is not null, _journal);
        Endpoint[] before;
        do
        {
            if (_phase != Phase.Built)
                throw HasStarted();
            before = Volatile.Read(ref _endpoints);
        }
        while (Interlocked.CompareExchange(ref _endpoints, [.. before, endpoint], before) != before);
    }

    private static InvalidOperationException HasStarted() => new("The server has started.");

    /// <summary>Where the server listens, in the order that it was told, <c>localhost</c> being two; and then where HTTP/3 is beside them. Empty until it starts.</summary>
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
        if (!TryGo(Phase.Built, Phase.Starts))
            throw HasStarted();
        try
        {
            StartOnce();
        }
        finally
        {
            bool runs = _timer is not null;
            if (!TryGo(Phase.Starts, runs ? Phase.Runs : Phase.Built))
            {
                _phase = Phase.Stops;
                Stop(runs);
            }
        }
    }

    private void StartOnce()
    {
        if (_endpoints.Length == 0)
            throw new InvalidOperationException("The server has nowhere to listen: HttpServer.CreateBuilder().Listen(\"http://localhost:8080\") says where, or RunAsync(\"http://localhost:8080\").");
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
            IPEndPoint where = tries % 2 != 0 ? endpoint.Address : FreeForUdp(endpoint.Address); // by turns: a port that is free for the one may be taken for the other, and on a busy machine most are
            ServerListener listener;
            try
            {
                listener = endpoint.Listens is not null
                    ? endpoint.Listens(context)
                    : OperatingSystem.IsLinux() && context.Rings is not null
                    ? new RingListener(context.Rings.Listen(where), _options.HandlersMayBlock, _stopping.Token)
                    : new SocketListener(where, _options.Backlog, _stopping.Token, _journal.FailedAgain);
            }
            catch (SocketException e) when (tries is > 1 and < MostTries && e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                continue; // now it is TCP that somebody has there
            }

            if (_http3 is not null && endpoint.Tls is not null && !endpoint.IsProxied)
            {
                try
                {
                    var address = new IPEndPoint(endpoint.Address.Address, listener.Address.Port);
                    var beside = new Endpoint(address, endpoint.Tls.For(TlsOffer.Http3), isHttp2: false) { Observer = endpoint.Observer };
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

    /// <summary>The address with a port that the system chooses for UDP. Windows keeps some for others by the hundred, for UDP alone, and for TCP chooses one after the other: it would be in the same hundred each time.</summary>
    private static IPEndPoint FreeForUdp(IPEndPoint address)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(address);
        return new IPEndPoint(address.Address, ((IPEndPoint)socket.LocalEndPoint!).Port);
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
            KeepAlive = SocketListener.AskedAfter,
            CloseTimeout = null, // its connections are looked at as they end too (ServerConnection.Tick)
            Failed = _journal.FailedAgain,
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
            connection.Place = _connections.Add(connection);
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
        _connections.Remove(connection.Place, connection);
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
            foreach (ServerConnection one in _connections.All())
            {
                try
                {
                    one.Tick();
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
    internal uint SecondsBetweenFiles { get; set; } = 10;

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
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _stopped, stopped, null) is { } before)
            return before.Task;
        _cuts = cancellationToken;
        while (true) // once, or again when it has just started, or failed to
        {
            if (TryGo(Phase.Built, Phase.Stops))
                Stop(runs: false);
            else if (TryGo(Phase.Runs, Phase.Stops))
                Stop(runs: true);
            else if (!TryGo(Phase.Starts, Phase.StartsToStop))
                continue;
            return stopped.Task;
        }
    }

    private void Stop(bool runs)
    {
        if (runs)
            Task.Run(StopOnceAsync);
        else
            _stopped!.SetResult();
    }

    private async Task StopOnceAsync()
    {
        try
        {
            await StopOnceAsync(_cuts).ConfigureAwait(false);
            _stopped!.SetResult();
        }
        catch (Exception e)
        {
            _stopped!.SetException(e);
        }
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
            foreach (ServerConnection one in _connections.All())
                one.Cut(CutReasons.ServerStops);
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

    /// <summary>Listens to an address in clear, beside those that it was told, and runs as <see cref="RunAsync()"/> does.</summary>
    /// <param name="url">Where to listen, as <see cref="HttpServerBuilder.Listen"/> takes it: <c>http://localhost:8080</c>.</param>
    /// <exception cref="ArgumentException">The URL does not say where to listen, or is that of TLS, which takes a certificate.</exception>
    public Task RunAsync(string url)
    {
        ListenUrl where = ListenUrl.Parse(url);
        if (where.IsHttps)
            throw new ArgumentException($"'{url}' takes a certificate: HttpServer.CreateBuilder().Listen(\"{url}\").UseCertificate(\"site.crt\", \"site.key\").Build().", nameof(url));
        for (int i = 0; i < where.Addresses.Length; i++)
            Add(new Endpoint(where.Addresses[i], null, isHttp2: false) { MayBeMissing = i > 0 });
        return RunAsync();
    }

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
