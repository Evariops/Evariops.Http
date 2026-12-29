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

await using HttpServer server = new HttpServer(router)
    .Listen(new IPEndPoint(IPAddress.IPv6Any, 8080))
    .Listen(new IPEndPoint(IPAddress.IPv6Any, 8443), new TlsCertificate("server.crt", "server.key", offersHttp2: true, TlsProfile.Web));
await server.RunAsync(); // until Ctrl+C or SIGTERM, then the requests that run are answered
```

TLS is post-quantum: that of browsers is `TlsProfile.Web`, on .NET 11, and unless it is told otherwise a server takes nothing but ML-KEM and ML-DSA, which no
browser has yet.

[docs/scope.md](docs/scope.md) says what the project covers, what it leaves out, and what is still missing.

## Building and testing

You need Linux, OpenSSL 3.5, the .NET 11 SDK (see `global.json`) and the .NET 10 runtime. Until Evariops.IO.Rings.Transport is published, you also
need a clone of Evariops.IO that has it, beside this one or where `-p:RingsSource=...` says.

```sh
dotnet build Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release
dotnet run --project samples/WebServer -c Release -- /srv/www
```

HTTP/3 needs libmsquic, from the packages of Microsoft for your distribution. Its tests over a true QUIC are skipped without it; those of its engine are not.

## License

[MIT](LICENSE).
