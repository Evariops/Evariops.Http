# Evariops.Http.Kestrel

[Evariops.Http](https://github.com/Evariops/Evariops.Http) on the connections of Kestrel, in the place of its own HTTP. Kestrel configures the
endpoints, listens, counts its connections and stops them.

```csharp
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenAnyIP(8080, endpoint => endpoint.UseEngine(router));
    kestrel.ListenAnyIP(8443, endpoint => endpoint.UseEngine(router, new TlsContext("server.crt", "server.key", offersHttp2: true)));
});
```

The middleware of ASP.NET Core does not run on such an endpoint: the router serves it. TLS is the engine's, and not `UseHttps`.

It works with any transport of Kestrel. On Evariops.IO.Rings.Kestrel (io_uring), tell the ring that a client which resets its connection has
simply left, which spares an exception for each of them:

```csharp
endpoint.Use(next => connection =>
{
    if (connection.Features.Get<IRingConnectionFeature>() is { } ring)
        ring.EndsOnReset = true;
    return next(connection);
});
endpoint.UseEngine(router);
```
