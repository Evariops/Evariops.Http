# Evariops.Http.Quic

HTTP/3 for [Evariops.Http](https://github.com/Evariops/Evariops.Http): QUIC in C#, without a native library.

```csharp
var address = new IPEndPoint(IPAddress.IPv6Any, 443);
var strict = new TlsCertificate("strict.crt", "strict.key", offersHttp2: true);
var web = new TlsCertificate("web.crt", "web.key", offersHttp2: true, TlsProfile.Web);

await using HttpServer server = new HttpServer(router)
    .Listen(address, strict, web)
    .ListenHttp3(address, strict, web); // the same port, of UDP
await server.RunAsync();
```

Handlers are those of the other versions of HTTP, and so are the profiles of TLS: post-quantum, always. A client that has neither profile is refused, and
.NET's own is one of them: `HttpClient` offers no post-quantum key exchange over HTTP/3.

Browsers come to it once a response over TLS has told them where it is, by a field that your handlers add: `alt-svc: h3=":443"`.

UDP is carried by io_uring where the system has it, and by .NET's sockets elsewhere, as `HttpServerOptions.Transport` says for TCP. Handlers are run by the
thread pool either way.

A connection goes on when the router of a client gives it another port or address. On io_uring it slows down when routers say that they fill up (ECN), before they
drop anything.

On a host that has several addresses, an endpoint of "any" answers each client from the address that it speaks to on io_uring. .NET's sockets cannot be told so, and
the system chooses: listen there to the addresses that clients use, one by one.

The kernel gives a socket as much memory as `net.core.rmem_max` and `net.core.wmem_max` say, and the server asks for 4 MB. The defaults of many
distributions are less, and lose datagrams when many come at once.

Requirements: those of Evariops.Http.
