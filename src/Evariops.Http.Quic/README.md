# Evariops.Http.Quic

HTTP/3 for [Evariops.Http](https://github.com/Evariops/Evariops.Http): QUIC in C#, without a native library.

```csharp
await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("https://*")
    .UseCertificate("site.crt", "site.key")
    .UseHttp3() // the same port, of UDP
    .Build();

await app.RunAsync();
```

Handlers are those of the other versions of HTTP, and so are the key exchanges and the certificates. A client that has none of those that the server takes is refused, and
.NET's own is one of them unless `X25519` is among them: `HttpClient` offers no post-quantum key exchange over HTTP/3.

Browsers come to it once a response over TLS has told them where it is: `UseHttp3` has the first response of each connection do so, by `alt-svc: h3=":443"`. When clients reach the
server by another port than the one that it listens to, as behind the ports of a container, say which: `UseHttp3(announcedPort: 443)`.

`ListenHttp3` listens elsewhere than beside the others, and tells nobody: that field is then your handlers' to add.

UDP is carried by io_uring where the system has it, and by .NET's sockets elsewhere, as `options.Transport` says for TCP. On io_uring, a handler is run by the ring that
received its request, as for the other versions of HTTP: it is not to block, unless `options.HandlersMayBlock` has the thread pool run it. Over .NET's sockets the thread pool does.

A connection goes on when the router of a client gives it another port or address. On io_uring it slows down when routers say that they fill up (ECN), before they
drop anything.

On a host that has several addresses, an endpoint of "any" answers each client from the address that it speaks to on io_uring. .NET's sockets cannot be told so, and
the system chooses: listen there to the addresses that clients use, one by one.

The kernel gives a socket as much memory as `net.core.rmem_max` and `net.core.wmem_max` say, and the server asks for 4 MB. The defaults of many
distributions are less, and lose datagrams when many come at once.

Requirements: those of Evariops.Http.
