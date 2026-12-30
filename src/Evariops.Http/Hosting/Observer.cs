using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Tls;

namespace Evariops.Http.Hosting;

/// <summary>
/// What is told of the server: to whoever listens to the metrics and the traces of .NET, by the names that OpenTelemetry has for them, and to those that <see cref="HttpServerOptions"/> name. When nobody
/// listens, a request costs a look at that.
/// </summary>
/// <param name="options">Whom to tell.</param>
/// <param name="isTls">Whether its connections are over TLS.</param>
/// <param name="journal">What is written of the server, or null: that of the options.</param>
internal sealed class Observer(HttpServerOptions? options, bool isTls, Journal? journal = null)
{
    /// <summary>The name of the meter, and that of the source of traces.</summary>
    public const string Name = "Evariops.Http";

    private static readonly Meter s_meter = new(Name);
    private static readonly ActivitySource s_source = new(Name);

    private static readonly Histogram<double> s_duration = s_meter.CreateHistogram("http.server.request.duration", "s", "Duration of HTTP server requests.", tags: null,
        new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10] });

    private static readonly UpDownCounter<long> s_active = s_meter.CreateUpDownCounter<long>("http.server.active_requests", "{request}", "Number of active HTTP server requests.");
    private static readonly UpDownCounter<long> s_connections = s_meter.CreateUpDownCounter<long>("evariops.http.active_connections", "{connection}", "Connections that are served now.");
    private static readonly Counter<long> s_refused = s_meter.CreateCounter<long>("evariops.http.refused_connections", "{connection}", "Connections closed as they came: there were too many, of all or of one address, or no proxy said whose they were where one has to.");
    private static readonly Counter<long> s_handshakes = s_meter.CreateCounter<long>("evariops.http.failed_handshakes", "{handshake}", "TLS handshakes that failed, by reason: a client that has nothing in common with the server, for one.");
    private static readonly Counter<long> s_cut = s_meter.CreateCounter<long>("evariops.http.cut_connections", "{connection}", "Connections that the server cut, by reason.");

    /// <summary>For connections that no server of ours has: a host of its own, or none.</summary>
    public static readonly Observer None = new(null, isTls: false);

    static Observer()
    {
        s_meter.CreateObservableUpDownCounter("evariops.http.total_buffer_size", static () => HeldBytes.Now, "By", "What clients make the server hold: what is not whole, and what they do not take.");
        s_meter.CreateObservableUpDownCounter("evariops.http.total_buffer_size.limit", static () => HeldBytes.Most, "By", "What they may make it hold, all together.");
    }

    private readonly ServedHandler? _served = options?.Served;
    private readonly bool _logsRequests = options is { LogsRequests: true }, _isTold = options is { LogsRequests: true } or { Served: not null };
    private readonly Journal _journal = journal ?? (options is null ? Journal.None : new Journal(options.Logger));
    private static readonly KeyValuePair<string, object?> s_http = new("url.scheme", "http"), s_https = new("url.scheme", "https");

    /// <summary>That of the connections. A request may be of another, by what a proxy says.</summary>
    private readonly KeyValuePair<string, object?> _scheme = isTls ? s_https : s_http;

    private static KeyValuePair<string, object?> SchemeOf(Exchange exchange) => exchange.IsWatchedAsHttps ? s_https : s_http;

    // ---- Requests -----------------------------------------------------------------------------------------------

    private bool IsWanted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _isTold || s_duration.Enabled || s_active.Enabled || s_source.HasListeners();
    }

    /// <summary>Has a request served. <see cref="End"/> follows once it has its response, if <see cref="Exchange.IsWatched"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask Serve(Router router, Exchange exchange) => IsWanted ? ServeWatched(router, exchange) : router.Serve(exchange);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask ServeWatched(Router router, Exchange exchange)
    {
        exchange.IsWatched = true;
        exchange.BeganAt = Stopwatch.GetTimestamp();
        exchange.Route = null;
        exchange.IsWatchedAsHttps = exchange.IsHttps;
        exchange.IsActive = s_active.Enabled;
        if (exchange.IsActive)
            s_active.Add(1, MethodOf(exchange), SchemeOf(exchange));
        RequestLog? log = exchange.Log = _logsRequests && _journal.WantsRequests ? new RequestLog(exchange, (string)SchemeOf(exchange).Value!) : null;
        if (log is null && !s_source.HasListeners())
            return router.Serve(exchange);
        Activity? before = Activity.Current;
        IDisposable? scope = null;
        if (s_source.HasListeners())
            exchange.Activity = Trace(exchange);
        try
        {
            if (log is not null)
            {
                scope = _journal.Enter(log);
                _journal.Tell(RequestLog.Started, log.Starts(exchange));
            }

            return router.Serve(exchange); // what it waits for goes on within the activity and the scope
        }
        finally
        {
            Journal.Leave(scope);
            Activity.Current = before; // and the connection does not
        }
    }

    /// <summary>The last line of a request, within its scope and its activity.</summary>
    private void Log(RequestLog log, Exchange exchange, Exception? error, TimeSpan elapsed)
    {
        Activity? before = Activity.Current;
        if (exchange.Activity is { } activity)
            Activity.Current = activity;
        IDisposable? scope = _journal.Enter(log);
        _journal.Tell(RequestLog.Finished, log.Ends(exchange, error, elapsed));
        Journal.Leave(scope);
        Activity.Current = before;
    }

    /// <summary>The request has its response, or will have none. Its head is still there.</summary>
    public void End(Exchange exchange, Exception? error)
    {
        exchange.IsWatched = false;
        TimeSpan elapsed = Stopwatch.GetElapsedTime(exchange.BeganAt);
        string? failure = error is ClientGoneException ? "client_gone" : error is not null and not RequestException ? error.GetType().FullName : exchange.Status >= 500 ? StatusText(exchange.Status) : null;
        if (exchange.IsActive)
            s_active.Add(-1, MethodOf(exchange), SchemeOf(exchange));
        if (s_duration.Enabled)
        {
            var tags = new TagList { MethodOf(exchange), SchemeOf(exchange), { "http.response.status_code", exchange.Status }, { "network.protocol.version", VersionOf(exchange) } };
            if (exchange.Route?.Name is { } route)
                tags.Add("http.route", route);
            if (failure is not null)
                tags.Add("error.type", failure);
            s_duration.Record(elapsed.TotalSeconds, tags);
        }

        if (exchange.Log is { } log)
        {
            exchange.Log = null;
            Log(log, exchange, error, elapsed);
        }

        if (exchange.Activity is { } activity)
        {
            exchange.Activity = null;
            activity.SetTag("http.response.status_code", exchange.Status);
            if (exchange.Route?.Name is { } route)
            {
                activity.SetTag("http.route", route);
                activity.DisplayName = $"{activity.OperationName} {route}";
            }

            if (failure is not null)
                activity.SetTag("error.type", failure).SetStatus(ActivityStatusCode.Error);
            Activity? before = Activity.Current;
            activity.Stop();
            Activity.Current = before;
        }

        try
        {
            _served?.Invoke(exchange, elapsed);
        }
        catch (Exception e)
        {
            Tell(e, exchange, exchange.Client);
        }
    }

    /// <summary>The activity of a request, within that of its client if it has told one (W3C Trace Context). Null: whoever listens does not want this one.</summary>
    private Activity? Trace(Exchange exchange)
    {
        ActivityContext parent = default;
        if (exchange.TryGetHeader("traceparent"u8, out ReadOnlySpan<byte> told))
            ActivityContext.TryParse(Encoding.ASCII.GetString(told), exchange.TryGetHeader("tracestate"u8, out ReadOnlySpan<byte> state) ? Encoding.ASCII.GetString(state) : null, isRemote: true, out parent);
        string method = (string)MethodOf(exchange).Value!;
        if (s_source.StartActivity(method == "_OTHER" ? "HTTP" : method, ActivityKind.Server, parent) is not { } activity)
            return null;
        activity.SetTag("http.request.method", method).SetTag("url.scheme", SchemeOf(exchange).Value).SetTag("url.path", Encoding.ASCII.GetString(exchange.Path)).SetTag("network.protocol.version", VersionOf(exchange));
        if (exchange.Client is { } client)
            activity.SetTag("client.address", client.Address.ToString());
        if (exchange.TryGetHeader("user-agent"u8, out ReadOnlySpan<byte> agent))
            activity.SetTag("user_agent.original", Encoding.UTF8.GetString(agent));
        return activity;
    }

    private static readonly string[] s_methods = [.. Enum.GetValues<Verb>().Select(static v => v == Verb.Other ? "_OTHER" : v.ToString().ToUpperInvariant())];

    private static KeyValuePair<string, object?> MethodOf(Exchange exchange) => new("http.request.method", s_methods[(int)exchange.Verb]);

    private static string VersionOf(Exchange exchange) => exchange.Version is { Major: 1 } one ? one.Minor == 0 ? "1.0" : "1.1" : exchange.Version.Major == 2 ? "2" : "3";

    private static string StatusText(int status) => status == 500 ? "500" : status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---- Failures -----------------------------------------------------------------------------------------------

    /// <summary>A handler has failed: whoever wants to know is told, unless it is its client that left.</summary>
    public void Failed(Exception error, Exchange? exchange, IPEndPoint? client)
    {
        if (error is not (RequestException or ClientGoneException))
            Tell(error, exchange, client);
    }

    /// <summary>Something else did.</summary>
    public void Tell(Exception error, Exchange? exchange, IPEndPoint? client) => _journal.Failed(error, exchange, client);

    // ---- Connections --------------------------------------------------------------------------------------------

    public void Opened() => s_connections.Add(1, _scheme);

    public void Closed() => s_connections.Add(-1, _scheme);

    /// <summary>Why a connection is not served.</summary>
    public enum Refusal
    {
        TooMany,
        TooManyOfAddress,
        NoProxy,
        NoHeader,

        /// <summary>It was over before it was accepted, and nobody knows whose it was: so does a proxy that only looks whether the server is there. There is nothing to tell.</summary>
        HasLeft,
    }

    public void Refused(Refusal why, IPEndPoint? client)
    {
        if (why == Refusal.HasLeft)
            return;
        (string name, string reason) = why switch
        {
            Refusal.TooMany => ("all", "There are as many as the server takes (MaxConcurrentConnections)."),
            Refusal.TooManyOfAddress => ("address", "Its address has all the connections that one may have (MaxConcurrentConnectionsPerAddress)."),
            Refusal.NoProxy => ("not_a_proxy", "It came where the PROXY protocol is spoken, and is none of TrustedProxies."),
            _ => ("no_proxy_header", "It came where the PROXY protocol is spoken, and does not begin with it: the proxy is to be told to send it."),
        };
        s_refused.Add(1, new KeyValuePair<string, object?>("reason", name));
        _journal.OfClient(Journal.Of.Refusal, reason, client);
    }

    /// <summary>Why the connections that are left are cut in the end. That is told once, and not of each.</summary>
    public const string ServerStops = "The server stops.";

    public void Cut(string reason, IPEndPoint? client)
    {
        s_cut.Add(1, new KeyValuePair<string, object?>("reason", reason));
        if (reason != ServerStops)
            _journal.OfClient(Journal.Of.Cut, reason, client);
    }

    /// <summary>A client and the server do not agree on TLS, or the one breaks it.</summary>
    public void HandshakeFailed(TlsRefusal refusal, IPEndPoint? client)
    {
        s_handshakes.Add(1, new KeyValuePair<string, object?>("reason", refusal.Name));
        _journal.OfClient(Journal.Of.Handshake, refusal.Reason, client);
    }
}
