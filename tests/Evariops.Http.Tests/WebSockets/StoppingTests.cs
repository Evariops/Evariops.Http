using Evariops.Http.WebSockets;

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
}
