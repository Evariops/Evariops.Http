# Evariops.Http

A small and very fast HTTP server for .NET: HTTP/1.1, HTTP/2, HTTP/3, WebSockets and TLS, with static files and compression.

> **Status: alpha.** Nothing is released yet, and the API will change.

It stands alone: no ASP.NET Core and no framework, but .NET itself, the io_uring of
[Evariops.IO](https://github.com/Evariops/Evariops.IO), and two managed codecs. Where io_uring is refused, as in a container by default, .NET's sockets
take over.

```csharp
Router router = new Router()
    .Map(Verb.Get, "/hello", static exchange =>
    {
        exchange.Respond("text/plain"u8, "hello"u8);
        return default;
    })
    .Map(Verb.Get, "/files/", StaticFiles.Of("/srv/www"));

var strict = new TlsCertificate("strict.crt", "strict.key", offersHttp2: true);         // ML-KEM and ML-DSA, for who has them
var web = new TlsCertificate("web.crt", "web.key", offersHttp2: true, TlsProfile.Web);  // and for browsers

await using HttpServer server = new HttpServer(router)
    .Listen(new IPEndPoint(IPAddress.IPv6Any, 8080))
    .Listen(new IPEndPoint(IPAddress.IPv6Any, 8443), strict, web)
    .ListenHttp3(new IPEndPoint(IPAddress.IPv6Any, 8443), strict, web); // over UDP, from Evariops.Http.Quic
await server.RunAsync(); // until Ctrl+C or SIGTERM, then the requests that run are answered
```

TLS is 1.3 alone, in C#, and its key exchange is always post-quantum. A server has one of two profiles, or both: a strict one, whose certificate is post-quantum too and which no
browser has yet, and one for browsers, on .NET 11. An endpoint takes certificates of as many hosts as one likes, and follows their files: they are renewed without a restart.

[docs/scope.md](docs/scope.md) says what the project covers, what it leaves out, and what is still missing.

## Building and testing

You need Linux, OpenSSL 3.5, the .NET 11 SDK (see `global.json`) and the .NET 10 runtime. Until Evariops.IO.Rings.Transport is published, you also
need a clone of Evariops.IO that has it, beside this one or where `-p:RingsSource=...` says.

```sh
dotnet build Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release
dotnet run --project samples/WebServer -c Release -- /srv/www
```

## License

[MIT](LICENSE).
