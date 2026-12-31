using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using Microsoft.Extensions.Logging;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// The lines of requests are those of ASP.NET Core: what is expected here is what version 11 of it writes of the same requests, word for word, but for the lengths that it does not tell and we do.
/// </summary>
public sealed partial class RequestLogTests
{
    private readonly Logbook _book = new();
    private readonly Router _router;

    public RequestLogTests() => _router = new Router()
        .MapGet("/text", static x => x.Response.Text("Hello!"u8))
        .MapGet("/none", static x => x.Response.Status = 204)
        .MapGet("/fails", static _ => throw new InvalidOperationException("on purpose"))
        .MapGet("/stream", static async x =>
        {
            x.Response.Start("text/plain"u8, -1);
            await x.Response.WriteAsync(new ReadOnlySequence<byte>("a"u8.ToArray()));
        })
        .MapPost("/post", static async x => { await x.Request.ReadWholeAsync(100); x.Response.Json([new Spot(x.Request.Body.Length, 0)]); })
        .MapGet("/logs", async x =>
        {
            await Task.Yield();
            ((ILogger)_book).Log(LogLevel.Information, 100, "of the handler", null, static (text, _) => text);
        })
        .MapGet("/waits", static async x => await Task.Delay(Timeout.Infinite, x.ClientLeft))
        .MapGet("/ws", static async x =>
        {
            using WebSocketLink socket = x.AcceptWebSocket();
            await socket.WaitAsync();
        });

    [GeneratedRegex(@" \d+\.\d{4}ms$")]
    private static partial Regex Elapsed { get; }

    private Observer NewObserver(bool isTls = false, ILogger? logger = null) => new(new HttpServerOptions { Logger = logger ?? _book, LogsRequests = true }, isTls);

    /// <summary>What is logged of a request over HTTP/1.1. How long it took is there, whatever that is.</summary>
    private async Task<string[]> LinesOfAsync(string request)
    {
        _book.Clear();
        var connection = new EngineConnection(_router);
        connection.Clock.Observer = NewObserver();
        await connection.SendAsync(request);
        await connection.EndAsync();
        return Lines();
    }

    private async Task FinishedAsync(int count)
    {
        for (int i = 0; i < 500 && _book.Named(RequestLog.Finished).Length < count; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
    }

    private string[] Lines() => [.. _book.Lines.Where(static l => l.Id is 1 or 2).Select(static l =>
    {
        Assert.Equal((LogLevel.Information, l.Id == 2), (l.Level, Elapsed.IsMatch(l.Message)));
        return Elapsed.Replace(l.Message, "");
    })];

    // ---- The words --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("GET /text HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/text - - -", "Request finished HTTP/1.1 GET http://localhost:5000/text - 200 6 text/plain;+charset=utf-8")]
    [InlineData("GET /text?a=b%20c&d=%0A HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/text?a=b%20c&d=%0A - - -", "Request finished HTTP/1.1 GET http://localhost:5000/text?a=b%20c&d=%0A - 200 6 text/plain;+charset=utf-8")]
    [InlineData("HEAD /text HTTP/1.1", "Request starting HTTP/1.1 HEAD http://localhost:5000/text - - -", "Request finished HTTP/1.1 HEAD http://localhost:5000/text - 200 6 text/plain;+charset=utf-8")]
    [InlineData("GET /none HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/none - - -", "Request finished HTTP/1.1 GET http://localhost:5000/none - 204 - -")]
    [InlineData("GET /fails HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/fails - - -", "Request finished HTTP/1.1 GET http://localhost:5000/fails - 500 0 -")]
    [InlineData("GET /stream HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/stream - - -", "Request finished HTTP/1.1 GET http://localhost:5000/stream - 200 - text/plain")]
    [InlineData("GET /nowhere HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/nowhere - - -", "Request finished HTTP/1.1 GET http://localhost:5000/nowhere - 404 0 -")]
    [InlineData("GET /text HTTP/1.1\r\nContent-Type: a; b=\"c d\"", "Request starting HTTP/1.1 GET http://localhost:5000/text - a;+b=\"c+d\" -", "Request finished HTTP/1.1 GET http://localhost:5000/text - 200 6 text/plain;+charset=utf-8")]
    [InlineData("FROB /text HTTP/1.1", "Request starting HTTP/1.1 FROB http://localhost:5000/text - - -", "Request finished HTTP/1.1 FROB http://localhost:5000/text - 501 0 -")] // a 405 there
    [InlineData("GET /a%20b/%C3%A9 HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/a b/é - - -", "Request finished HTTP/1.1 GET http://localhost:5000/a b/é - 404 0 -")]
    [InlineData("GET /a/../b/./c%2fd%25e%FF HTTP/1.1", "Request starting HTTP/1.1 GET http://localhost:5000/b/c%2Fd%e%FF - - -", "Request finished HTTP/1.1 GET http://localhost:5000/b/c%2Fd%e%FF - 404 0 -")]
    public async Task A_request_has_the_lines_of_ASPNET_Core(string request, string starts, string ends) =>
        Assert.Equal([starts, ends], await LinesOfAsync($"{request}\r\nHost: localhost:5000\r\n\r\n"));

    [Fact]
    public async Task Its_body_is_told_of()
    {
        Assert.Equal(["Request starting HTTP/1.1 POST http://a/post - application/json 7", "Request finished HTTP/1.1 POST http://a/post - 200 15 application/json"],
            await LinesOfAsync("POST /post HTTP/1.1\r\nHost: a\r\nContent-Type: application/json\r\nContent-Length: 7\r\n\r\n{\"a\":1}"));
        Assert.Equal(["Request starting HTTP/1.1 POST http://a/post - - -", "Request finished HTTP/1.1 POST http://a/post - 200 15 application/json"],
            await LinesOfAsync("POST /post HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n\r\n"));
        Assert.Equal(["Request starting HTTP/1.0 GET http:///text - - -", "Request finished HTTP/1.0 GET http:///text - 200 6 text/plain;+charset=utf-8"], await LinesOfAsync("GET /text HTTP/1.0\r\n\r\n"));
    }

    /// <summary>A path is anybody's to write. ASP.NET Core writes these as what they stand for: one may begin a line of its own there, or have a terminal hide the one before.</summary>
    [Theory]
    [InlineData("/a%0D%0ARequest%20finished")]
    [InlineData("/a%1B%5B2J")]
    [InlineData("/a%C2%9B2J")]
    [InlineData("/a%E2%80%AEb")] // what follows is read from right to left
    [InlineData("/a%E2%80%A8b")]
    [InlineData("/a%00")]
    public async Task Nobody_writes_lines_of_their_own(string path) =>
        Assert.Equal([$"Request starting HTTP/1.1 GET http://a{path} - - -", $"Request finished HTTP/1.1 GET http://a{path} - 404 0 -"], await LinesOfAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n"));

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task They_are_the_same_over_each_version(int version)
    {
        Observer observer = NewObserver(isTls: true);
        if (version == 2)
        {
            var connection = new EngineConnection(_router, isHttp2: true);
            (connection.Clock.Observer, connection.Clock.IsTls) = (observer, true);
            await connection.SendAsync([.. Preface, .. Get(1, "/text?a=b"), .. Get(3, "/none")]);
            connection.TakeAnswer();
        }
        else
        {
            var quic = new QuicInMemory(_router, observer);
            await (await quic.AskAsync(Http3Client.Get("/text?a=b"))).AnswerAsync();
            await FinishedAsync(1); // its line comes behind its response, and the next request does not wait for it
            await (await quic.AskAsync(Http3Client.Get("/none"))).AnswerAsync();
        }

        await FinishedAsync(2);
        string host = (string)_book.Lines[0].Of["Host"]!;
        Assert.NotEmpty(host);
        Assert.Equal(
        [
            $"Request starting HTTP/{version} GET https://{host}/text?a=b - - -", $"Request finished HTTP/{version} GET https://{host}/text?a=b - 200 6 text/plain;+charset=utf-8",
            $"Request starting HTTP/{version} GET https://{host}/none - - -", $"Request finished HTTP/{version} GET https://{host}/none - 204 - -",
        ], Lines());
    }

    /// <summary>One that leaves before its response has none: 499, as ASP.NET Core has it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_client_that_leaves_has_a_status_of_its_own(int version)
    {
        var connection = new EngineConnection(_router, isHttp2: version == 2);
        connection.Clock.Observer = NewObserver();
        if (version == 2)
            await connection.SendAsync([.. Preface, .. Get(1, "/waits"), .. Frame(RstStream, 0, 1, [0, 0, 0, 8])]);
        else
            await connection.SendAsync("GET /waits HTTP/1.1\r\nHost: a\r\n\r\n");
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await _book.WaitAsync(RequestLog.Finished);
        Assert.EndsWith("/waits - 499 - -", Lines()[^1]);
        Assert.Empty(_book.Failures);
    }

    [Fact]
    public async Task A_WebSocket_is_one_request()
    {
        string[] lines = await LinesOfAsync("GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        Assert.Equal(["Request starting HTTP/1.1 GET http://a/ws - - -", "Request finished HTTP/1.1 GET http://a/ws - 101 - -"], lines);
    }

    // ---- What they are made of --------------------------------------------------------------------------------

    [Fact]
    public async Task What_they_are_made_of_has_the_names_of_ASPNET_Core()
    {
        await LinesOfAsync("POST /post?a=b HTTP/1.1\r\nHost: localhost:5000\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: 7\r\n\r\n{\"a\":1}");
        IReadOnlyDictionary<string, object?> starts = Assert.Single(_book.Named(1)).Of, ends = Assert.Single(_book.Named(2)).Of;
        Assert.Equal(new Dictionary<string, object?>
        {
            ["Protocol"] = "HTTP/1.1", ["Method"] = "POST", ["ContentType"] = "application/json; charset=utf-8", ["ContentLength"] = 7L, ["Scheme"] = "http", ["Host"] = "localhost:5000", ["PathBase"] = "", ["Path"] = "/post", ["QueryString"] = "?a=b",
            ["{OriginalFormat}"] = "Request starting {Protocol} {Method} {Scheme}://{Host}{PathBase}{Path}{QueryString} - {ContentType} {ContentLength}",
        }, starts);
        Assert.InRange(Assert.IsType<double>(ends["ElapsedMilliseconds"]), 0, 60_000);
        Assert.Equal(new Dictionary<string, object?>
        {
            ["ElapsedMilliseconds"] = ends["ElapsedMilliseconds"], ["StatusCode"] = 200, ["ContentType"] = "application/json", ["ContentLength"] = 15L, ["Protocol"] = "HTTP/1.1", ["Method"] = "POST", ["Scheme"] = "http", ["Host"] = "localhost:5000",
            ["PathBase"] = "", ["Path"] = "/post", ["QueryString"] = "?a=b",
            ["{OriginalFormat}"] = "Request finished {Protocol} {Method} {Scheme}://{Host}{PathBase}{Path}{QueryString} - {StatusCode} {ContentLength} {ContentType} {ElapsedMilliseconds}ms",
        }, ends);
    }

    /// <summary>What a handler logs is found with the request that it was for, and the two lines of that with each other.</summary>
    [Fact]
    public async Task What_a_handler_logs_is_within_its_request()
    {
        const string One = "GET /logs?a=b HTTP/1.1\r\nHost: a\r\n\r\n";
        await LinesOfAsync(One + One);
        Assert.Equal([1, 100, 2, 1, 100, 2], _book.Lines.Select(static l => l.Id));
        string connection = Assert.IsType<string>(_book.Lines[0].Within["ConnectionId"]);
        Assert.Matches("^[0-9A-V]{13}$", connection);
        Assert.All(_book.Lines.Index(), l => Assert.Equal(new Dictionary<string, object?> { ["ConnectionId"] = connection, ["RequestPath"] = "/logs", ["RequestId"] = $"{connection}:{1 + (l.Index / 3):X8}" }, l.Item.Within));
        await LinesOfAsync(One);
        Assert.NotEqual(connection, _book.Lines[0].Within["ConnectionId"]);
        ((ILogger)_book).Log(LogLevel.Information, 100, "of nobody", null, static (text, _) => text);
        Assert.Empty(_book.Lines[^1].Within);
    }

    /// <summary>By what a proxy says that is trusted: the server itself was asked in clear.</summary>
    [Theory]
    [InlineData("10.0.0.1:9", "https")]
    [InlineData("192.0.2.1:9", "http")]
    public async Task A_line_has_the_scheme_that_the_client_used(string peer, string scheme)
    {
        var proxies = new TrustedProxies([System.Net.IPNetwork.Parse("10.0.0.0/8")]);
        var connection = new EngineConnection(_router) { Client = System.Net.IPEndPoint.Parse(peer) };
        connection.Clock.Observer = NewObserver();
        connection.Clock.Proxies = proxies.Has(connection.Client.Address) ? proxies : null;
        await connection.SendAsync("GET /text HTTP/1.1\r\nHost: a\r\nX-Forwarded-Proto: https\r\n\r\n");
        await connection.EndAsync();
        Assert.StartsWith($"Request starting HTTP/1.1 GET {scheme}://a/text ", _book.Named(RequestLog.Started)[0].Message, StringComparison.Ordinal);
        Assert.StartsWith($"Request finished HTTP/1.1 GET {scheme}://a/text ", _book.Named(RequestLog.Finished)[0].Message, StringComparison.Ordinal);
    }

    // ---- When they are not wanted -----------------------------------------------------------------------------

    [Fact]
    public async Task There_are_none_unless_the_server_is_told()
    {
        var connection = new EngineConnection(_router);
        connection.Clock.Observer = new Observer(new HttpServerOptions { Logger = _book, Served = static (_, _) => { } }, isTls: false);
        await connection.SendAsync("GET /text HTTP/1.1\r\nHost: a\r\n\r\n");
        await connection.EndAsync();
        Assert.Empty(_book.Lines);
    }

    /// <summary>A logger that has them turned off, or on again, while the server runs.</summary>
    [Fact]
    public async Task There_are_none_while_the_logger_wants_none()
    {
        var logger = new Switched(_book);
        var connection = new EngineConnection(_router);
        connection.Clock.Observer = NewObserver(logger: logger);
        foreach (bool isOn in (bool[])[false, true, false])
        {
            logger.IsOn = isOn;
            await connection.SendAsync("GET /text HTTP/1.1\r\nHost: a\r\n\r\n");
        }

        await connection.EndAsync();
        Assert.Equal([1, 2], _book.Lines.Select(static l => l.Id));
    }

    private sealed class Switched(ILogger inner) : ILogger
    {
        public bool IsOn { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => IsOn;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
