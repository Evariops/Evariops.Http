using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.WebSockets;

public sealed class StoppingTests
{
    private const string Upgrade = "GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

    private static readonly Router s_router = new Router().Map(Verb.Get, "/ws", static async exchange =>
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket();
        if (socket is null)
            return;
        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    });

    /// <summary>1001: the server goes away. Otherwise each WebSocket would hold it for as long as it may take to stop.</summary>
    [Fact]
    public async Task A_WebSocket_is_closed_when_the_server_stops()
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync(Upgrade);
        connection.TakeAnswer();
        connection.Wait(1000);
        Assert.False(connection.Served.IsCompleted); // it may say nothing for as long as it likes
        connection.Stop();
        connection.Wait(1);
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal([0x88, 2, 0x03, 0xE9], connection.TakeAnswer());
        Assert.Null(connection.Aborted);
    }

    /// <summary>The server had begun to stop when the handler took the WebSocket: it is told as the others were.</summary>
    [Fact]
    public async Task One_that_is_accepted_after_the_server_began_to_stop_is_closed_too()
    {
        var goesOn = new TaskCompletionSource();
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/ws", async exchange =>
        {
            await goesOn.Task;
            using WebSocketLink? socket = exchange.AcceptWebSocket();
            while (await socket!.WaitAsync())
            {
            }
        }), isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndHeaders, 1, [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws"), .. Literal(":authority", "a")])]);
        connection.Stop();
        connection.Wait(2);
        connection.TakeAnswer();
        goesOn.SetResult();
        for (int i = 0; i < 100 && !connection.Served.IsCompleted; i++) // the handler goes on when it can
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
            connection.Wait(1);
        }

        Assert.True(connection.Served.IsCompletedSuccessfully);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: Data, Payload: [0x88, 2, 0x03, 0xE9] });
    }
}
