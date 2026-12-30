using Evariops.Http;
using Evariops.Http.WebSockets;

// The smallest server that shows each part: a response, the files of a directory, and a WebSocket
var app = new HttpServer(new HttpServerOptions { Failed = Console.Error.WriteLine });

app.MapGet("/", exchange => exchange.RespondCompressed("text/plain; charset=utf-8"u8, "Hello from Evariops.Http"u8));
app.MapFiles("/files", args is [var directory, ..] ? directory : Directory.GetCurrentDirectory());
app.MapGet("/ws", Echo);

Console.WriteLine("http://localhost:8080, until Ctrl+C");
await app.RunAsync("http://localhost:8080");

static async ValueTask Echo(Exchange exchange)
{
    using WebSocketLink? socket = exchange.AcceptWebSocket();
    if (socket is null)
    {
        if (!exchange.HasStarted)
            exchange.Respond(400);
        return;
    }

    do
    {
        while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
            socket.Write(kind, message);
    }
    while (await socket.WaitAsync());
}
