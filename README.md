# Evariops.Http

A small and very fast HTTP server for .NET: HTTP/1.1, HTTP/2, WebSockets and TLS, with static files and compression.

> **Status: alpha.** Nothing is released yet, and the API will change.

| Library | What it does |
|:--|:--|
| [Evariops.Http](src/Evariops.Http/README.md) | The server's engine, over the bytes of any connection. No reference to ASP.NET Core |
| [Evariops.Http.Kestrel](src/Evariops.Http.Kestrel/README.md) | The engine on the connections of Kestrel, which listens, accepts and stops them |

```csharp
Router router = new Router()
    .Map(Verb.Get, "/hello", static exchange =>
    {
        exchange.Respond("text/plain"u8, "hello"u8);
        return default;
    })
    .Map(Verb.Get, "/files/", StaticFiles.Of("/srv/www"));

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(8080, endpoint => endpoint.UseEngine(router)));
builder.Build().Run();
```

[docs/scope.md](docs/scope.md) says what the project covers, what it leaves out, and what is still missing.

## Building and testing

You need Linux, OpenSSL 3, the .NET 11 SDK (see `global.json`) and the .NET 10 runtime.

```sh
dotnet build Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release
dotnet run --project samples/WebServer -c Release -- /srv/www
```

## License

[MIT](LICENSE).
