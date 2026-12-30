# Evariops.Http

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10 | 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)](https://dotnet.microsoft.com/download)

A small, fast HTTP server for .NET that stands on its own. No ASP.NET Core, no framework: a server, a router, and your code.

It speaks HTTP/1.1, HTTP/2, HTTP/3 and WebSockets, does its own TLS 1.3, serves static files and compresses responses. We wrote all of that in C#, QUIC and the TLS
handshake included. The cryptography underneath is OpenSSL's, through .NET: some things are better not improvised.

> **This is an alpha.** There is no package yet, and the API will still change. Look around, play with it, tell us what breaks, but don't put it in
> production just yet.

## Say hello

```csharp
using System.Net;
using Evariops.Http;

Router router = new Router()
    .Map(Verb.Get, "/", static exchange =>
    {
        exchange.Respond("text/plain"u8, "Hello!"u8);
        return default; // nothing to wait for
    });

await using HttpServer server = new HttpServer(router)
    .Listen(new IPEndPoint(IPAddress.Loopback, 8080));

await server.RunAsync(); // until Ctrl+C
```

```console
$ curl http://localhost:8080
Hello!
```

That is a whole program. A handler gets an `Exchange`, which is the request and its response in one object, and it looks the same whichever version of HTTP the
client speaks. The `u8` are there because the server works on UTF-8 bytes from end to end, so your text doesn't have to become a `string` along the way.

## Try it

You need Linux and the .NET 11 SDK, plus OpenSSL 3.5 or later for TLS. Nothing is on NuGet yet, so you clone two repositories side by side: this one, and
[Evariops.IO](https://github.com/Evariops/Evariops.IO), which brings io_uring.

```sh
git clone https://github.com/Evariops/Evariops.IO.git
git clone https://github.com/Evariops/Evariops.Http.git
cd Evariops.Http
dotnet run --project samples/WebServer -c Release -- ~/Pictures
```

Now <http://localhost:8080> says hello, `/files/cat.jpg` shows your cat if there is a `cat.jpg` in that folder, and `/ws` is a WebSocket that repeats
whatever you tell it. The [whole sample](samples/WebServer/Program.cs) is about 40 lines.

## A few more things it does

**Files, parameters and JSON.** A route that ends with a slash takes everything below it, and `exchange.Rest` is what follows. For JSON, bring the serializer
you like:

```csharp
using System.Text.Json;
using Evariops.Http.Files;

Router router = new Router()
    .Map(Verb.Get, "/files/", StaticFiles.Of("/srv/www"))
    .Map(Verb.Get, "/hello/", static exchange =>
    {
        exchange.Respond("text/plain"u8, [.. "Hello, "u8, .. exchange.Rest, .. "!"u8]);
        return default;
    })
    .Map(Verb.Get, "/time", static exchange =>
    {
        exchange.RespondCompressed("application/json"u8, JsonSerializer.SerializeToUtf8Bytes(DateTimeOffset.UtcNow));
        return default;
    });
```

**HTTPS, and HTTP/3 with it.** HTTP/3 lives in a second library, `Evariops.Http.Quic`, so you only take it if you want it:

```csharp
using Evariops.Http.Tls;

var address = new IPEndPoint(IPAddress.IPv6Any, 8443);
var certificate = new TlsCertificate("web.crt", "web.key", offersHttp2: true, TlsProfile.Web);

await using HttpServer server = new HttpServer(router)
    .Listen(address, certificate)        // HTTP/1.1 and HTTP/2, over TCP
    .ListenHttp3(address, certificate);  // HTTP/3, over UDP
```

To try it at home with curl, this makes a certificate that the server accepts:

```sh
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-384 -noenc -days 30 \
    -subj /CN=localhost -addext subjectAltName=DNS:localhost -keyout web.key -out web.crt
```

Browsers start with HTTP/2, and only move to HTTP/3 once a response tells them where it is. Your handlers do that, with `exchange.AddHeader("alt-svc"u8, "h3=\":8443\""u8)`.

When you renew a certificate, just replace the files: the server notices, and nobody is disconnected.

**And also** gRPC-ready trailers, WebSocket compression, OpenTelemetry-style metrics and traces, limits against slow or greedy clients, and a shutdown that lets
running requests finish.

## Is it fast?

It is built to be. The hot path allocates nothing per request, connections run on io_uring (or on .NET's sockets where io_uring is refused, as in a
container by default), and a change that makes the server slower doesn't get in.

We have no benchmark to show you yet, though, so don't take our word for it. A load generator is on the to-do list, and the numbers will come with it.

## Does it behave?

We test it against the RFCs, section by section, and against thousands of slow, broken and hostile clients. In December 2026 we also ran the test suites that
other people wrote for servers. Among them:

| Suite | Result |
|:--|:--|
| h2spec (HTTP/2) | 146 of 147, and the last one is skipped by the suite |
| h3spec (HTTP/3) | all 85 cases that apply |
| gRPC interop client | 28 of 28 |
| Autobahn (WebSockets) | 493 of 517; the others send messages above our 1 MB limit |

What they found wrong is fixed, and has a test here. [The full list](docs/scope.md#what-the-suites-of-others-say-of-it) has the other suites, and the cases we
don't pass, with the reasons.

## Before you get attached

- **It runs on Linux only**, for now.
- **TLS is 1.3 with a post-quantum key exchange, or nothing.** That is on purpose, and it has a price: browsers older than Chrome and Edge 131, Firefox 132 or
  Safari 26 are turned away. By Cloudflare's count, that is still over a quarter of browser traffic.
- **There are two TLS profiles.** `Web` is the one for browsers, and needs .NET 11. `Strict`, the default, is post-quantum down to the certificate: it is for
  services where you run both ends, and no browser supports it yet. An endpoint can offer both.
- **.NET's `HttpClient` can't reach it over HTTP/3**, because it offers no post-quantum key exchange there. Over HTTP/3, use a browser or a recent curl.
- **Handlers shouldn't block.** Awaiting is fine; a `Task.Result` holds up other clients too. If you can't avoid it, there is an option: `HandlersMayBlock`.
- **Static files are basic**: no `ETag`, no `Range`, no directory listing.
- **Authentication, sessions, templates and middleware are left out**, on purpose. If you need those, ASP.NET Core does them well.

## Where to go next

- [The guide to the server](src/Evariops.Http/README.md): options, memory, logs and metrics, proxies, TLS, stopping.
- [The guide to HTTP/3](src/Evariops.Http.Quic/README.md).
- [The scope](docs/scope.md): what is covered, what is left out, what is still missing, and why.

To build everything and run the tests, you also need the .NET 10 runtime:

```sh
dotnet build Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release
```

If your clone of Evariops.IO is somewhere else, add `-p:RingsSource=/path/to/Evariops.IO`.

## License

[MIT](LICENSE). Have fun.
