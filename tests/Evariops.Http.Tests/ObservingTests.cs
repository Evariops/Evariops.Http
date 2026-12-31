using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Diagnostics;
using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using Microsoft.Extensions.Logging;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>What is told of requests: to whoever the server was told of, and to those that listen to the metrics and the traces of .NET. The same, whatever the version of HTTP.</summary>
/// <remarks>What .NET measures is of the whole process: no other server is to answer meanwhile.</remarks>
[Collection(nameof(Alone))]
public sealed class ObservingTests
{
    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private readonly ConcurrentQueue<string> _served = new();
    private readonly Logbook _failed = new();
    private readonly string _root = $"/{Guid.NewGuid():N}"; // others run beside these, and the metrics are of the whole process
    private readonly Router _router;
    private readonly HttpServerOptions _options;
    private Activity? _within;

    public ObservingTests()
    {
        _options = new HttpServerOptions
        {
            Served = (exchange, elapsed) => _served.Enqueue($"{exchange.Request.Verb} {Encoding.ASCII.GetString(exchange.Request.Path)[_root.Length..]} {exchange.Response.Status} {exchange.Version.ToString(2)} {elapsed >= TimeSpan.Zero}"),
            Logger = _failed,
            LogsRequests = true,
        };
        _router = new Router()
            .Map(Verb.Get, _root + "/hello", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, "hello"u8);
                return default;
            })
            .Map(Verb.Get, _root + "/later/{*rest}", async exchange =>
            {
                await Task.Yield();
                _within = Activity.Current;
                exchange.Response.Status = 202;
                exchange.Response.Send("text/plain"u8, "later"u8);
            })
            .Map(Verb.Get, _root + "/fails", static _ => throw new InvalidDataException("It fails."))
            .Map(Verb.Get, _root + "/fails-later", static async _ =>
            {
                await Task.Yield();
                throw new FileNotFoundException("It is not there."); // which is an IOException, and not of the client
            })
            .Map(Verb.Get, _root + "/fails-midway", static async exchange =>
            {
                exchange.Response.Start("text/plain"u8, -1);
                await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("some"u8.ToArray()));
                await Task.Yield();
                throw new InvalidDataException("It fails.");
            })
            .Map(Verb.Post, _root + "/small", static async exchange => { await exchange.Request.ReadWholeAsync(10); exchange.Response.Number(exchange.Request.Body.Length); })
            .Map(Verb.Get, _root + "/ws", static async exchange =>
            {
                using WebSocketLink socket = exchange.AcceptWebSocket();
                await socket.WaitAsync();
                throw new InvalidDataException("It fails.");
            });
    }

    /// <summary>One request by itself, until the server has done with it.</summary>
    private async Task AskAsync(int version, string path, string method = "GET", int body = 0, bool isWhole = true, string? parent = null)
    {
        var observer = new Observer(_options, isTls: false);
        if (version == 3)
        {
            var quic = new QuicInMemory(_router, observer);
            QuicInMemoryStream stream = quic.Open();
            byte[][] fields = [.. Http3Client.Request(method, _root + path), .. parent is null ? (byte[][])[] : [Http3Client.Literal("traceparent", parent)]];
            await stream.SendAsync([.. Http3Client.Block(fields), .. body > 0 ? Http3Client.Frame(Http3Client.Data, new byte[body]) : []], ends: isWhole);
            if (!isWhole)
            {
                await stream.TakenAsync();
                stream.Reset();
            }

            await stream.Over;
            await UntilAsync(() => !_served.IsEmpty);
            quic.Leave();
            return;
        }

        var connection = new EngineConnection(_router, isHttp2: version == 2);
        connection.Clock.Observer = observer;
        if (version == 2)
        {
            byte[] head = [.. Literal(":method", method), 0x86, .. Literal(":path", _root + path), .. Literal(":authority", "a"), .. parent is null ? [] : Literal("traceparent", parent)];
            await connection.SendAsync([.. Preface, .. Frame(Headers, (byte)(body == 0 ? EndHeaders | EndStream : EndHeaders), 1, head), .. body > 0 ? Frame(Data, isWhole ? EndStream : (byte)0, 1, new byte[body]) : []]);
        }
        else
        {
            await connection.SendAsync($"{method} {_root}{path} HTTP/1.1\r\nHost: a\r\n{(parent is null ? "" : $"traceparent: {parent}\r\n")}{(body > 0 ? $"Content-Length: {(isWhole ? body : body + 1)}\r\n" : "")}\r\n{new string('a', body)}");
        }

        if (isWhole)
            await UntilAsync(() => !_served.IsEmpty);
        await connection.LeaveAsync();
        if (version == 1 && path == "/fails-midway")
            await Assert.ThrowsAsync<InvalidDataException>(() => connection.Served.WaitAsync(TimeSpan.FromSeconds(5), Cancelled)); // the host hears of it too, for the connection ends
        else
            await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        await UntilAsync(() => !_served.IsEmpty);
    }

    private static async Task UntilAsync(Func<bool> isSo)
    {
        for (int i = 0; i < 500 && !isSo(); i++)
            await Task.Delay(10, Cancelled);
        Assert.True(isSo());
    }

    // ---- Accesses -----------------------------------------------------------------------------------------------------

    public static readonly MatrixTheoryData<int, string> Accesses = new([1, 2, 3], ["GET /hello 200", "GET /later/x 202", "HEAD /hello 200", "GET /none 404", "POST /hello 405", "GET /fails 500", "GET /fails-later 500"]);

    [Theory]
    [MemberData(nameof(Accesses))]
    public async Task Each_request_is_told_of_once_it_has_its_response(int version, string what)
    {
        string[] parts = what.Split(' ');
        await AskAsync(version, parts[1], parts[0]);
        string verb = parts[0][0] + parts[0][1..].ToLowerInvariant();
        Assert.Equal([$"{verb} {parts[1]} {parts[2]} {(version == 1 ? "1.1" : $"{version}.0")} True"], _served);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_body_that_is_refused_is_told_of_by_its_status(int version)
    {
        await AskAsync(version, "/small", "POST", body: 11);
        Assert.StartsWith("Post /small 413 ", Assert.Single(_served));
        Assert.Empty(_failed.Failures); // of nobody's failure
    }

    // ---- Failures -----------------------------------------------------------------------------------------------------

    public static readonly MatrixTheoryData<int, string> Failures = new([1, 2, 3], ["/fails", "/fails-later", "/fails-midway"]);

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_handler_that_fails_is_told_of(int version, string path)
    {
        await AskAsync(version, path);
        Logbook.Line failure = Assert.Single(_failed.Failures);
        Assert.Equal(("GET", _root + path, path == "/fails-midway"), (failure.Of["Method"], failure.Of["Path"], failure.Message.Contains("had begun", StringComparison.Ordinal)));
        Assert.IsType(path == "/fails-later" ? typeof(FileNotFoundException) : typeof(InvalidDataException), failure.Exception);
        Assert.Contains($"GET {_root}{path}", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Its handler gets an exception, and the server has not failed.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_client_that_leaves_is_no_failure(int version)
    {
        await AskAsync(version, "/small", "POST", body: 5, isWhole: false);
        Assert.Empty(_failed.Failures);
        Assert.Single(_served);
    }

    [Fact]
    public async Task The_handler_of_a_WebSocket_that_fails_is_told_of_too()
    {
        var connection = new EngineConnection(_router);
        connection.Clock.Observer = new Observer(_options, isTls: false);
        await connection.SendAsync($"GET {_root}/ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        Assert.StartsWith("Get /ws 101 ", Assert.Single(_served));
        await connection.LeaveAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.Served.WaitAsync(TimeSpan.FromSeconds(5), Cancelled));
        Assert.IsType<InvalidDataException>(Assert.Single(_failed.Failures).Exception);
    }

    private sealed class Failing : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => throw new InvalidOperationException("No.");

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => throw new InvalidOperationException("No.");
    }

    /// <summary>Whoever is told may fail too: nobody else suffers from it.</summary>
    [Fact]
    public async Task Whoever_is_told_may_fail()
    {
        var connection = new EngineConnection(_router);
        connection.Clock.Observer = new Observer(new HttpServerOptions { Served = static (_, _) => throw new InvalidOperationException("No."), Logger = new Failing(), LogsRequests = true }, isTls: false);
        for (int i = 0; i < 3; i++)
        {
            await connection.SendAsync($"GET {_root}/hello HTTP/1.1\r\nHost: a\r\n\r\n");
            Assert.EndsWith("hello", Encoding.ASCII.GetString(connection.TakeAnswer()));
        }
    }

    // ---- Metrics ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, "/hello", 200, "/hello", null)]
    [InlineData(2, "/later/some/thing", 202, "/later/{*rest}", null)]
    [InlineData(3, "/hello", 200, "/hello", null)]
    [InlineData(1, "/none", 404, null, null)]
    [InlineData(1, "/fails", 500, "/fails", "System.IO.InvalidDataException")]
    [InlineData(2, "/fails", 500, "/fails", "System.IO.InvalidDataException")]
    [InlineData(3, "/fails", 500, "/fails", "System.IO.InvalidDataException")]
    public async Task Each_request_is_measured(int version, string path, int status, string? route, string? error)
    {
        var measured = new ConcurrentQueue<Dictionary<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument is { Meter.Name: "Evariops.Http", Name: "http.server.request.duration", Unit: "s" })
                listener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            Assert.InRange(seconds, 0, 60);
            measured.Enqueue(tags.ToArray().ToDictionary(static t => t.Key, static t => t.Value));
        });
        listener.Start();
        await AskAsync(version, path);
        Dictionary<string, object?>[] mine = [.. measured.Where(m => route is null ? !m.ContainsKey("http.route") && Equals(m["http.response.status_code"], status) : Equals(m.GetValueOrDefault("http.route"), _root + route))];
        Assert.NotEmpty(mine);
        Assert.Equal(("GET", version == 3 ? "https" : "http", version == 1 ? "1.1" : $"{version}", (object)status), (mine[0]["http.request.method"], mine[0]["url.scheme"], mine[0]["network.protocol.version"], mine[0]["http.response.status_code"]!));
        Assert.Equal(error, mine[0].GetValueOrDefault("error.type"));
    }

    // ---- Traces -------------------------------------------------------------------------------------------------------

    /// <summary>What a handler does belongs to its request, and the request to what its client was doing.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_request_is_traced_within_what_its_client_does(int version)
    {
        var traced = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Evariops.Http",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = traced.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        await AskAsync(version, "/later/x", parent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        Activity mine = Assert.Single(traced, a => (string?)a.GetTagItem("url.path") == _root + "/later/x");
        Assert.Equal(("0af7651916cd43dd8448eb211c80319c", "b7ad6b7169203331", ActivityKind.Server), (mine.TraceId.ToString(), mine.ParentSpanId.ToString(), mine.Kind));
        Assert.Equal(($"GET {_root}/later/{{*rest}}", (object?)202, (object?)(_root + "/later/{*rest}")), (mine.DisplayName, mine.GetTagItem("http.response.status_code"), mine.GetTagItem("http.route")));
        Assert.Same(mine, _within);
        Assert.All((int[])[1, 2], id => Assert.Same(mine, Assert.Single(_failed.Named(id)).Traced)); // for its lines to be found by its trace
        Assert.Null(Activity.Current);
    }
}

/// <summary>Tests that run when no other does.</summary>
[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;
