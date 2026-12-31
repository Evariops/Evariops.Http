using Evariops.Http;
using Evariops.Http.WebSockets;

namespace WebServer;

/// <summary>Responses that last: events that leave one by one, and a WebSocket.</summary>
internal static class Live
{
    public static void MapLive(this IRoutes routes)
    {
        routes.MapGet("/countdown", async (Exchange exchange, CancellationToken left, int from = 5) => // cancelled once the client has left
        {
            exchange.Response.AddHeader("cache-control"u8, "no-store"u8);
            exchange.Response.Start("text/event-stream"u8, length: -1); // nobody knows how long it is
            for (int i = Math.Clamp(from, 0, 60); i >= 0; i--)
            {
                await exchange.Response.WriteAsync($"data: {i}\n\n");
                await exchange.Response.FlushAsync(); // now, and not with the next
                if (i > 0)
                    await Task.Delay(TimeSpan.FromSeconds(1), left);
            }
        });

        routes.MapGet("/echo", EchoAsync);
    }

    private static async ValueTask EchoAsync(Exchange exchange)
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket(new() { MaxMessageSize = 64 * 1024 });
        if (socket is null)
        {
            if (!exchange.Response.HasStarted)
                exchange.Problem(400, "This is a WebSocket: ask for one.");
            return;
        }

        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    }
}
