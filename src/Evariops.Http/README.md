# Evariops.Http

A small and very fast HTTP server for .NET, without ASP.NET Core: HTTP/1.1, HTTP/2, WebSockets and TLS, with static files and compression.

```csharp
Router router = new Router().Map(Verb.Get, "/hello", static exchange =>
{
    exchange.Respond("text/plain"u8, "hello"u8);
    return default;
});

await using HttpServer server = new HttpServer(router).Listen(new IPEndPoint(IPAddress.IPv6Any, 8080));
await server.RunAsync();
```

| Namespace | Contents |
|:--|:--|
| `Evariops.Http` | `HttpServer`; `Router`, `Handler` and `Exchange`: a request and its response, the same whatever the version of HTTP |
| `Evariops.Http.Files` | static files |
| `Evariops.Http.WebSockets` | the server's side of a WebSocket |
| `Evariops.Http.Tls` | the certificate of an endpoint, and TLS by the system's OpenSSL |
| `Evariops.Http.Hosting` | for the connections of another transport: `HttpEngine.ServeAsync` serves any `IDuplexPipe`, with a `ConnectionWatch` |

Everything else is internal: `Http1`, `Http2`, `Compression`, `Protocol` (what the versions of HTTP share) and `Buffers`.

## Stopping

`RunAsync` stops on Ctrl+C or SIGTERM; `StopAsync` does the same on demand. Nothing more is accepted, the connections that wait for a request
end, and the requests that run are answered. What still runs after `HttpServerOptions.StopTimeout`, 30 seconds by default, is cut.

Requirements: Linux, .NET 10 or 11, OpenSSL 3 for TLS.
