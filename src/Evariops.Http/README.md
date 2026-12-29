# Evariops.Http

A small and very fast HTTP server for .NET, without ASP.NET Core: HTTP/1.1, HTTP/2, HTTP/3, WebSockets and TLS, with static files and compression.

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

Everything else is internal: `Http1`, `Http2`, `Http3`, `Compression`, `Protocol` (what the versions of HTTP share) and `Buffers`.

## Handlers do not block

On io_uring, a request is served by the ring that received it, which serves other connections too. A handler that awaits is fine; one that blocks its
thread (`Task.Result`, a contended lock, a synchronous call) keeps them all waiting. For such code, set `HttpServerOptions.HandlersMayBlock`: the thread
pool runs it, a little slower.

`HttpServer.IsOnRings` tells what carries the connections, and `HttpServerOptions.Transport` decides it. The default profiles of Docker and Podman refuse
io_uring: allow `io_uring_setup`, `io_uring_enter` and `io_uring_register` in one of your own, or the server runs on .NET's sockets.

## HTTP/3

```csharp
var tls = new TlsCertificate("server.crt", "server.key", offersHttp2: true);
var address = new IPEndPoint(IPAddress.IPv6Any, 443);
server.Listen(address, tls);
if (HttpServer.IsHttp3Supported)
    server.ListenHttp3(address, tls); // the same port, of UDP
```

It takes .NET's QUIC, and that a native library, libmsquic, which the packages of Microsoft have for most distributions; the images of .NET do not have it.
Browsers come to it once a response over TLS has told them where it is, by a field that your handlers add: `alt-svc: h3=":443"`.

## Stopping

`RunAsync` stops on Ctrl+C or SIGTERM; `StopAsync` does the same on demand. Nothing more is accepted, the connections that wait for a request
end, and the requests that run are answered. What still runs after `HttpServerOptions.StopTimeout`, 30 seconds by default, is cut.

Requirements: Linux, 6.1 or later for io_uring; .NET 10 or 11; OpenSSL 3 for TLS; libmsquic for HTTP/3.
