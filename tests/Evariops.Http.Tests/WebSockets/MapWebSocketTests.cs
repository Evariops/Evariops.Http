using System.Net;
using System.Net.WebSockets;
using System.Text;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Tests.WebSockets;

/// <summary>Routes of WebSockets: a handler has one, and what it wants of the request; a client that asks for none, or not as it has to, is told so by the server.</summary>
public sealed class MapWebSocketTests : IAsyncDisposable
{
    private readonly HttpServer _app = new();
    private readonly HttpClient _client;

    public MapWebSocketTests()
    {
        _app.MapWebSocket("/echo", EchoAsync, new() { MaxMessageSize = 10 })
            .MapWebSocket("/plain", async socket => await EchoAsync(socket))
            .MapWebSocket("/chat/{room}", async (string room, int[] seat, WebSocketLink socket, CancellationToken left, [FromCookie] string? user = "nobody", [FromHeader("x-rank")] int rank = 0) =>
            {
                Assert.False(left.IsCancellationRequested);
                socket.Write(MessageKind.Text, Encoding.UTF8.GetBytes($"{room} {seat.Sum()} {user} {rank}"));
                await EchoAsync(socket);
            })
            .MapWebSocket("/task", Slowly)
            .MapGet("/both", static async exchange =>
            {
                if (!exchange.Request.IsWebSocket)
                {
                    exchange.Response.Text("a page"u8);
                    return;
                }

                string name = exchange.Request.TryGetQuery("name"u8, out ReadOnlySpan<byte> given) ? Encoding.UTF8.GetString(given) : "nobody";
                using WebSocketLink socket = exchange.AcceptWebSocket();
                string over = Assert.Throws<ObjectDisposedException>(() => exchange.Request.TryGetQuery("name"u8, out _)).Message;
                Assert.Contains("it is a WebSocket now", over);
                Assert.Throws<InvalidOperationException>(() => exchange.AcceptWebSocket());
                socket.Write(MessageKind.Text, Encoding.UTF8.GetBytes(name));
                await EchoAsync(socket);
            })
            .MapGet("/late", static exchange =>
            {
                exchange.Response.Text("done"u8);
                Assert.Throws<InvalidOperationException>(() => exchange.AcceptWebSocket());
            });
        _app.MapGroup("/rooms/{room}").MapWebSocket("/ws", async (string room, WebSocketLink socket) =>
        {
            socket.Write(MessageKind.Text, Encoding.UTF8.GetBytes(room));
            await EchoAsync(socket);
        });
        _client = _app.CreateClient();
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static async ValueTask EchoAsync(WebSocketLink socket)
    {
        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    }

    private static Task Slowly(WebSocketLink socket) => EchoAsync(socket).AsTask();

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<ClientWebSocket> OpenAsync(int version, string path, Action<ClientWebSocketOptions>? tell = null)
    {
        var socket = new ClientWebSocket { Options = { HttpVersion = new Version(version, version == 1 ? 1 : 0), HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact, CollectHttpResponseDetails = true } };
        tell?.Invoke(socket.Options);
        try
        {
            await socket.ConnectAsync(new Uri("ws://localhost" + path), _client, Cancelled);
            return socket;
        }
        catch (WebSocketException e)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            throw new InvalidOperationException($"{(int)status}", e);
        }
    }

    private static async Task<string> HearAsync(ClientWebSocket socket)
    {
        var into = new byte[1000];
        WebSocketReceiveResult got = await socket.ReceiveAsync(into, Cancelled);
        return got.CloseStatus is { } why ? $"over: {(int)why}" : Encoding.UTF8.GetString(into, 0, got.Count);
    }

    private static Task SayAsync(ClientWebSocket socket, string text) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, Cancelled);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_handler_has_the_WebSocket_and_what_it_wants_of_the_request(int version)
    {
        foreach (string path in (string[])["/echo", "/plain", "/task"])
        {
            using ClientWebSocket socket = await OpenAsync(version, path);
            await SayAsync(socket, "hello");
            Assert.Equal("hello", await HearAsync(socket));
        }

        using ClientWebSocket chat = await OpenAsync(version, "/chat/caf%C3%A9?seat=1&seat=41", static o =>
        {
            o.SetRequestHeader("Cookie", "user=Ada");
            o.SetRequestHeader("X-Rank", "7");
        });
        Assert.Equal("café 42 Ada 7", await HearAsync(chat));
        await SayAsync(chat, "hello");
        Assert.Equal("hello", await HearAsync(chat));

        using ClientWebSocket alone = await OpenAsync(version, "/chat/a");
        Assert.Equal("a 0 nobody 0", await HearAsync(alone));
        using ClientWebSocket ofGroup = await OpenAsync(version, "/rooms/7/ws");
        Assert.Equal("7", await HearAsync(ofGroup));
    }

    /// <summary>What it is told of the WebSocket is done.</summary>
    [Fact]
    public async Task It_says_how_large_a_message_may_be()
    {
        using ClientWebSocket socket = await OpenAsync(1, "/echo");
        await SayAsync(socket, "ten letter");
        Assert.Equal("ten letter", await HearAsync(socket));
        await SayAsync(socket, "ten letters");
        Assert.Equal("over: 1009", await HearAsync(socket));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_client_that_sends_something_else_has_no_WebSocket(int version)
    {
        Assert.Equal("400", (await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(version, "/chat/a?seat=x"))).Message);
        Assert.Equal("400", (await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(version, "/chat/a", static o => o.SetRequestHeader("X-Rank", "high")))).Message);
        Assert.Equal("404", (await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(version, "/nowhere"))).Message);
    }

    [Fact]
    public async Task A_client_that_asks_for_none_is_told_what_there_is()
    {
        const string Told = """{"title":"Bad Request","status":400,"detail":"This is a WebSocket, and the request asks for none."}""";
        foreach (string path in (string[])["/echo", "/chat/a", "/rooms/7/ws"])
        {
            using HttpResponseMessage answer = await _client.GetAsync(path, Cancelled);
            Assert.Equal(HttpStatusCode.UpgradeRequired, answer.StatusCode);
            Assert.Equal(("websocket", "13"), (answer.Headers.Upgrade.ToString(), Assert.Single(answer.Headers.GetValues("sec-websocket-version"))));
            Assert.Equal(Told.Replace("Bad Request", "Upgrade Required").Replace("400", "426"), await answer.Content.ReadAsStringAsync(Cancelled));

            using var second = new HttpRequestMessage(HttpMethod.Get, path) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage other = await _client.SendAsync(second, Cancelled);
            Assert.Equal((HttpStatusCode.BadRequest, Told), (other.StatusCode, await other.Content.ReadAsStringAsync(Cancelled))); // there is no upgrade over HTTP/2
            Assert.False(other.Headers.Contains("upgrade"));
        }

        Router router = new Router().MapWebSocket("/", EchoAsync);
        Assert.Equal(Told, Encoding.UTF8.GetString(Http3Client.BodyOf(await (await new QuicInMemory(router).AskAsync(Http3Client.Get("/"))).AnswerAsync())));
        Assert.StartsWith("HTTP/1.1 400 ", await EngineConnection.AnswerAsync(router, "GET / HTTP/1.0\r\nConnection: upgrade\r\nUpgrade: websocket\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 405 ", await EngineConnection.AnswerAsync(router, "POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 0\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 400 ", await EngineConnection.AnswerAsync(router,
            "GET / HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nContent-Length: 1\r\n\r\na"));
        Assert.Equal("done", await _client.GetStringAsync("/late", Cancelled));
    }

    /// <summary>Once there is a WebSocket the request is over, whose memory is of another by then: whoever reads it is told, and gets nothing of anybody.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task One_route_may_have_both_a_page_and_a_WebSocket(int version)
    {
        Assert.Equal("a page", await _client.GetStringAsync("/both", Cancelled));
        using ClientWebSocket socket = await OpenAsync(version, "/both?name=Ada");
        Assert.Equal("Ada", await HearAsync(socket));
        await SayAsync(socket, "hello");
        Assert.Equal("hello", await HearAsync(socket));
    }

    /// <summary>HTTP/3 has no other client here: what it opens is an extended CONNECT, as for HTTP/2.</summary>
    [Fact]
    public async Task It_is_so_over_HTTP_3_too()
    {
        var quic = new QuicInMemory(new Router().MapWebSocket("/{room}", async (string room, WebSocketLink socket) =>
        {
            socket.Write(MessageKind.Text, Encoding.UTF8.GetBytes(room));
            await EchoAsync(socket);
        }));
        QuicInMemoryStream stream = quic.Open();
        await stream.SendAsync(Http3Client.Block([Http3Client.Literal(":method", "CONNECT"), Http3Client.Literal(":protocol", "websocket"), Http3Client.Literal(":scheme", "https"), Http3Client.Literal(":authority", "a"),
            Http3Client.Literal(":path", "/seven")]));
        string heard = "";
        while (!heard.Contains("seven", StringComparison.Ordinal))
            heard += Encoding.Latin1.GetString(await stream.TakeAsync());
    }
}
