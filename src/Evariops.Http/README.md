# Evariops.Http

The engine of a small and very fast HTTP server for .NET: HTTP/1.1, HTTP/2, WebSockets and TLS over the bytes of any connection, with
static files and compression.

It does not listen: a host gives it connections. [Evariops.Http.Kestrel](https://github.com/Evariops/Evariops.Http/blob/main/src/Evariops.Http.Kestrel/README.md)
is one, on Kestrel. For another, call `HttpEngine.ServeAsync` with an `IDuplexPipe` and a `ConnectionWatch` for each connection.

| Namespace | For whom | Contents |
|:--|:--|:--|
| `Evariops.Http` | applications | `Router`, `Handler`, `Exchange`: a request and its response, the same whatever the version of HTTP |
| `Evariops.Http.Files` | applications | static files |
| `Evariops.Http.WebSockets` | applications | the server's side of a WebSocket |
| `Evariops.Http.Tls` | applications and hosts | the certificate of an endpoint, and TLS by the system's OpenSSL |
| `Evariops.Http.Hosting` | hosts | what serves a connection, and what watches over it |

Everything else is internal: `Http1`, `Http2`, `Compression`, `Protocol` (what the versions of HTTP share) and `Buffers`.

Requirements: Linux, .NET 10 or 11, OpenSSL 3 for TLS.
