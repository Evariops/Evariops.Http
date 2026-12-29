using Evariops.Http;
using Evariops.Http.Files;
using Evariops.Http.WebSockets;

// The smallest server that shows each part: a response, the files of a directory, and a WebSocket
Router router = new Router()
    .Map(Verb.Get, "/", static exchange =>
    {
        exchange.RespondCompressed("text/plain; charset=utf-8"u8, "Hello from Evariops.Http"u8);
        return default;
    })
    .Map(Verb.Get, "/files/", StaticFiles.Of(args is [var directory, ..] ? directory : Directory.GetCurrentDirectory()))
    .Map(Verb.Get, "/ws", Echo);

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenLocalhost(8080, endpoint => endpoint.UseEngine(router)));
builder.Build().Run();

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
