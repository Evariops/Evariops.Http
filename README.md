# Evariops.Http

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10 | 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)](https://dotnet.microsoft.com/download)

A small, fast HTTP server for .NET that stands on its own. No ASP.NET Core, no framework: a server, a router, and your code.

It speaks HTTP/1.1, HTTP/2, HTTP/3 and WebSockets, does its own TLS 1.3, serves static files and compresses responses. We wrote all of that in C#, QUIC and the TLS
handshake included. The cryptography underneath is OpenSSL's, through .NET, or AWS-LC's if you add it: some things are better not improvised.

> **This is an alpha.** There is no package yet, and the API will still change. Look around, play with it, tell us what breaks, but don't put it in
> production just yet.

## Say hello

```csharp
using Evariops.Http;

var app = new HttpServer();

app.MapGet("/", exchange => exchange.Response.Text("Hello!"u8));

await app.RunAsync("http://localhost:8080"); // until Ctrl+C
```

```console
$ curl http://localhost:8080
Hello!
```

That is a whole program. A handler gets an `Exchange`, which is the request and its response in one object, and it looks the same whichever version of HTTP the
client speaks. When it has something to wait for, make it `async`. The `u8` is there because the server works on UTF-8 bytes from end to end, so your text doesn't
have to become a `string` along the way.

Or leave the `Exchange` out, say what you need, and return the response:

```csharp
app.MapGet("/hello/{name}", (string name) => $"Hello, {name}!");
app.MapGet("/add", (int a, int b = 1) => a + b);                 // /add?a=41
app.MapGet("/slow", async () => { await Task.Delay(100); return "Better late than never"; });
```

If you know ASP.NET Core's minimal APIs, you know these. There is no reflection behind them: the code that reads `name` and sends your text is generated when you
build, and it costs what you would have written by hand. A lambda it can't handle is a compile error, not a surprise at run time.

## Try it

You need Linux or Windows and the .NET 11 SDK, plus OpenSSL 3.5 or later for TLS on Linux. Nothing is on NuGet yet, so you clone three repositories side by side: this one,
[Evariops.IO](https://github.com/Evariops/Evariops.IO), which brings io_uring, and [ManagedCompressions](https://github.com/Evariops/ManagedCompressions), which makes responses smaller.

```sh
git clone https://github.com/Evariops/Evariops.IO.git
git clone https://github.com/Evariops/ManagedCompressions.git
git clone https://github.com/Evariops/Evariops.Http.git
cd Evariops.Http
dotnet run --project samples/WebServer -c Release -- ~/Pictures
```

Now <http://localhost:8080> says hello, and `/files/cat.jpg` shows your cat if there is a `cat.jpg` in that folder. <https://localhost:8443> is there too, over HTTP/3 if you like.

No OpenSSL 3.5? The sample says so and stops: take `"https://localhost:8443"`, the certificate and `UseHttp3` out of [Program.cs](samples/WebServer/Program.cs), and you still have the rest.

The sample is a small application, with a file for each subject. Start with whatever you came for:

| | |
|:--|:--|
| [Program.cs](samples/WebServer/Program.cs) | options, where it listens, HTTPS and HTTP/3 |
| [Application.cs](samples/WebServer/Application.cs) | the routes, their groups, and the files of a folder |
| [Notes.cs](samples/WebServer/Notes.cs) | an API in JSON, with its errors |
| [Sessions.cs](samples/WebServer/Sessions.cs) | cookies and headers |
| [Uploads.cs](samples/WebServer/Uploads.cs) | large bodies, and files to download |
| [Live.cs](samples/WebServer/Live.cs) | events that leave one by one, and a WebSocket |
| [Pages.cs](samples/WebServer/Pages.cs) | HTML, a redirection, and a 404 of its own |
| [ApplicationTests.cs](samples/WebServer.Tests/ApplicationTests.cs) | testing all that, without a network |

## A few more things it does

**JSON.** Mark your types, then take them and return them. Nothing found? Return `null`, and that's a 404. A body that doesn't read is a 400, and the client is told where it went wrong:

```csharp
using Evariops.Formats.SimdJson;

var users = new ConcurrentDictionary<int, User>();

app.MapGet("/users", () => users.Values);
app.MapGet("/users/{id}", (int id) => users.GetValueOrDefault(id));
app.MapPost("/users", (User user) => users[user.Id] = user);

[SimdJsonSerializable]
partial record User(int Id, string Name);
```

That is [Evariops.Formats.SimdJson](https://github.com/Evariops/Evariops.Formats), which comes with the server. If you'd rather use another serializer, give its bytes to
`exchange.Response.Send("application/json"u8, bytes)`.

**Other answers than 200.** Return a `Reply`. Problems go out as `application/problem+json`, the standard way to say what is wrong:

```csharp
app.MapPost("/users", (User user) => users.TryAdd(user.Id, user)
    ? Reply.Created($"/users/{user.Id}", user)
    : Reply.Problem(409, "Somebody has this id already."));
app.MapGet("/people", () => Reply.Redirect("/users"));
```

**Pages, files, headers and cookies.** All in the lambda, still without a surprise at run time:

```csharp
app.MapGet("/", () => Reply.Html("<h1>Hello</h1>"));
app.MapGet("/invoice", () => Reply.File(new DirectoryInfo("/srv"), "invoice.pdf", downloadName: "Invoice.pdf"));
app.MapGet("/me", ([FromCookie] string? session, [FromHeader("accept-language")] string? language) => ...);
```

JSON and pages are compressed for the clients that ask for it. Cookies are closed by default: HTTPS only, hidden from scripts, and not sent along from other sites.

**Files.** One line for a whole folder: browsers don't download again what hasn't changed, and downloads and videos can pick up from anywhere. And `{*path}` when you want everything that is left of a path for yourself. You can add routes in any order, the most precise one wins:

```csharp
app.MapFiles("/files", "/srv/www");
app.MapGet("/wiki/{*path}", (string path) => $"You are looking for {path}");
```

**HTTPS, and HTTP/3 with it.** HTTP/3 lives in a second library, `Evariops.Http.Quic`, so you only take it if you want it:

```csharp
using Evariops.Http.Tls;

await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("https://localhost:8443")                // HTTP/1.1 and HTTP/2, over TCP
    .UseCertificate(TlsCertificate.ForDevelopment())
    .UseHttp3()                                      // and HTTP/3 beside them, over UDP
    .Build();

app.MapGet("/", () => "Hello, and nobody else can read this!");
await app.RunAsync();
```

That certificate is made for your machine the first time, and kept, so you only tell your browser or curl to trust it once:

```sh
curl --cacert ~/.local/share/Evariops.Http/localhost.crt https://localhost:8443/
```

The builder is for whatever a server has to know before it starts. You can call its methods in any order, and `Build()` tells you when something is missing. For real, give it your own certificate: `.UseCertificate("site.crt", "site.key")`.

What your users send today stays safe from tomorrow's quantum computers: that's the default, and today's browsers are fine with it.

Browsers start with HTTP/2, and only move to HTTP/3 once a response tells them where it is. `UseHttp3` takes care of that too.

When you renew a certificate, just replace the files: the server notices, and nobody is disconnected.

**Faster TLS.** Most of what a new HTTPS connection costs is cryptography. A third library, `Evariops.Http.AwsLc`, does it with [AWS-LC](https://github.com/aws/aws-lc) instead of the system's
OpenSSL, and halves that cost or better:

```csharp
HttpServer.CreateBuilder().UseAwsLc() // and the rest
```

Your clients won't notice. You take on one duty, though: your distribution won't patch it for you, so keep the package up to date.

**Logs.** The server says on the standard error where it listens, what goes wrong and why somebody could not connect, or tells it to any `ILogger` you give it. Want every request in there too? They look just like ASP.NET Core's:

```csharp
HttpServer.CreateBuilder().Configure(options => options.LogsRequests = true) // and the rest
```

**Tests.** `app.CreateClient()` gives you an `HttpClient` that talks to your app in memory: no port, no network, and the real HTTP code all the way through.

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
| Autobahn (WebSockets) | 493 of 517; the others send messages above our default limit of 1 MB |

What they found wrong is fixed, and has a test here. [The full list](docs/scope.md#what-the-suites-of-others-say-of-it) has the other suites, and the cases we
don't pass, with the reasons.

## Before you get attached

- **It is for today's systems.** On Linux that's the latest long-term kernel, 6.18 today; on Windows it's 11 24H2 and Server 2025. Older ones may work, but nobody looks after them. Linux is where it is fast: io_uring has no
  equivalent on Windows, where connections use .NET's sockets. Windows and arm64 are new, and we haven't run the tests there yet.
- **TLS is 1.3 with a post-quantum key exchange, or nothing, unless you ask for less.** That is on purpose, and it has a price: browsers older than Chrome and Edge 131, Firefox 132 or
  Safari 26 are turned away. By Cloudflare's count, that is still over a quarter of browser traffic.
- **Post-quantum by default means .NET 11**, or .NET 10 with `Evariops.Http.AwsLc`: the key exchange of browsers needs it. If you're stuck with older clients, `.UseKeyExchanges(TlsKeyExchanges.PostQuantum | TlsKeyExchanges.X25519)` takes them, but what they send isn't
  safe from a future quantum computer.
- **Certificates are ECDSA P-384, RSA (2048 bits or more) or ML-DSA-87.** P-256, which Let's Encrypt gives you unless you ask for another, is refused: ask certbot for `--elliptic-curve secp384r1`.
- **.NET's `HttpClient` can't reach it over HTTP/3**, because it offers no post-quantum key exchange there. Over HTTP/3, use a browser or a recent curl.
- **Handlers shouldn't block.** Awaiting is fine; a `Task.Result` holds up other clients too. If you can't avoid it, there is an option: `HandlersMayBlock`.
- **Static files are basic**: no `index.html` and no directory listing. `ETag`, `304` and `Range` are there, one range at a time.
- **Authentication, sessions, templates and middleware are left out**, on purpose. If you need those, ASP.NET Core does them well.

## Where to go next

- [The guide to the server](src/Evariops.Http/README.md): options, memory, logs and metrics, proxies, TLS, stopping.
- [The guide to HTTP/3](src/Evariops.Http.Quic/README.md).
- [The guide to AWS-LC](src/Evariops.Http.AwsLc/README.md).
- [The scope](docs/scope.md): what is covered, what is left out, what is still missing, and why.

To build everything and run the tests, you also need the .NET 10 runtime:

```sh
dotnet build Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release
dotnet test --solution Evariops.Http.slnx -c Release -p:Aot=true   # the same tests, made native
```

If your clones of Evariops.IO and ManagedCompressions are somewhere else, add `-p:RingsSource=/path/to/Evariops.IO` and `-p:CompressionsSource=/path/to/ManagedCompressions`.

## License

[MIT](LICENSE). Have fun.
