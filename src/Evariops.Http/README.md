# Evariops.Http

A small and very fast HTTP server for .NET, without ASP.NET Core: HTTP/1.1, HTTP/2, WebSockets and TLS, with static files and compression; and
HTTP/3, by `Evariops.Http.Quic`.

```csharp
var app = new HttpServer();

app.MapGet("/hello", exchange => exchange.Response.Text("hello"u8));
app.MapPost("/users", (User user) => $"Hello, {user.Name}");
app.MapFiles("/files", "/srv/www");

await app.RunAsync("http://*:8080");
```

| Namespace | Contents |
|:--|:--|
| `Evariops.Http` | `HttpServer`, and `HttpServerBuilder`, that says where it listens and what it is; `Routes`, the ways to say what serves a path; and `Exchange`: a request (`HttpRequest`) and its response (`HttpResponse`), the same whatever the version of HTTP |
| `Evariops.Http.Files` | static files |
| `Evariops.Http.WebSockets` | the server's side of a WebSocket |
| `Evariops.Http.Tls` | the certificates of a server, and the key exchanges that its clients may have |
| `Evariops.Http.Hosting` | for the connections of another transport: `HttpEngine.ServeAsync` serves any `IDuplexPipe` by a `Router`, with a `ConnectionWatch` |

Everything else is internal: `Http1`, `Http2`, `Http3`, `Compression`, `Protocol` (what the versions of HTTP share) and `Buffers`.

## Routes

```csharp
app.MapGet("/users/me", () => "you");
app.MapGet("/users/{id}", (int id) => ...);
app.MapPost("/users/{id}/posts", async exchange => ...);
app.MapGet("/pages/{*path}", exchange => ...);       // all that is left of the path, slashes included, or nothing: exchange.Request.Rest

IRoutes api = app.MapGroup("/api/v1");
api.MapGet("/", exchange => ...);                    // /api/v1
api.MapGet("/time", exchange => ...);                // /api/v1/time
```

Of the routes that serve a path, the most precise does, in whatever order they were added: a name goes before a parameter, and that before the rest, from the first segment on. If it does not have the method, the
next one may. Two routes of the same paths and the same method are refused as they are added. So is one that comes once the server has started: it is an exception, and not a route that some requests would find.

A path is what it is written: `/users/` is not `/users`. A parameter has a segment for itself, and may be anything: what it has to be is for its handler to say. It comes without its escapes, and a slash may
have been one of them. So it is no name of a file until somebody has looked at it; `MapFiles` does. A handler that takes the `Exchange` has it by `exchange.Request.TryGetParameter("id"u8, out int id)`.

## Handlers

A handler takes the `Exchange`, and responds by it. `exchange => ...` waits for nothing, `async exchange => ...` does. When it ends without a response, the client gets one that has no body, of the status that it
has set, or a 204.

```csharp
app.MapGet("/hello", exchange =>
{
    exchange.Request.TryGetHeader("accept-language"u8, out ReadOnlySpan<byte> language); // what the client says
    exchange.Response.AddHeader("content-language"u8, "fr"u8);                           // what it is told
    exchange.Response.Text("Bonjour"u8);
});
```

`exchange.Request` is what the client asks, and `exchange.Response` what it gets, so that it is always said which of them a call is about. A body that is there whole goes at once:

| | |
|:--|:--|
| `Text`, `Html`, `Json`, `Number` | that, with its type |
| `Problem(422, "...")` | what is wrong, in JSON (see below) |
| `SendStatus(401)` | a status, without a body |
| `Send("image/png"u8, bytes)`, `SendCompressed` | bytes of any type, as they are or compressed for who takes that. `SendStatic`, for bytes that never change, spares a copy: a large one is sent from where it is, over each version of HTTP |
| `SendFileAsync(directory, "7.pdf")` | a file (see below) |

A response is given once: a second one is an `InvalidOperationException`. Nothing of a request is read before it is asked for: of a field, the server makes sure that it is one and remembers where it is, and no more.

Names and values are bytes or texts, as you have them: `AddHeader("x-frame-options"u8, "DENY"u8)`, `AddHeader("x-request-id", id)`. The first is written as it is, and goes faster. A body that you make as you go is
written the same way:

```csharp
app.MapGet("/count", async exchange =>
{
    exchange.Response.Start("text/plain"u8, length: -1); // -1: you do not know yet
    for (int i = 0; i < 10; i++)
        await exchange.Response.WriteAsync($"{i}\n");
});
```

The status and the fields leave with the head of the response, at `Start` or with a body that is whole. What is said of them later is an `InvalidOperationException`: nobody would get it.

The body of a request is waited for, and is then `Body`:

```csharp
app.MapPost("/sign", async exchange =>
{
    await exchange.Request.ReadWholeAsync();
    exchange.Response.Text(Convert.ToHexString(SHA256.HashData(exchange.Request.Body)));
});

app.MapPost("/sum", async exchange =>
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    while (await exchange.Request.ReadAsync())      // piece by piece, however long it is
        hash.AppendData(exchange.Request.Body);
    exchange.Response.Text(Convert.ToHexString(hash.GetCurrentHash()));
});

app.MapPut("/files/one", async exchange =>
{
    await using FileStream file = File.Create("/srv/one");
    await exchange.Request.CopyToAsync(file);
});
```

It is the memory of the server itself, that nothing was copied for, and that serves again: so it is a `ReadOnlySpan<byte>`, which C# lets nobody keep, neither in a field nor until after an `await`. What has to last longer is copied:
`Body.ToArray()`.

A handler may answer without the body, or before all of it has come. Its client has the response at once. Whoever still waits for the body in that handler is told that it is over, by an `IOException`; what the client goes on
sending is dropped as it comes, and the connection serves the next request.

Any other lambda or method is given what its parameters say, and what it returns is the response:

```csharp
app.MapGet("/users/{id}", (int id) => $"User {id}");                       // from the path: 400 when it is no number
app.MapGet("/search", (string q, int page = 1, string? sort = null) => ...); // from the query: 400 without q
app.MapPost("/jobs", async (Exchange exchange, CancellationToken left) => ...); // the request itself, and whether its client is still there
app.MapGet("/files/{name}", (ReadOnlySpan<byte> name) => ...);              // the bytes of the text: nothing is allocated
```

| It takes | |
|:--|:--|
| `Exchange`, `CancellationToken` | the request, and `ClientLeft` |
| a `string`, a number, a `Guid`, a date, an `enum`, any `IParsable<T>`, a `ReadOnlySpan<byte>` | the parameter of the path that has its name, or else the value of the query |
| a type of JSON, or an array of them | the body of the request |
| an array of those: `string[] tag`, `int[] id` | all the values that the query has under that name, or an array of none |
| any of those texts, with `[FromHeader("x-api-key")]` or `[FromCookie("session")]` | that field, or that cookie (see below) |

| It returns | |
|:--|:--|
| a `string`, a `ReadOnlySpan<byte>` | a text, that is no HTML (see below) |
| a type of JSON, many of them, a whole number, a `bool` | that, in JSON |
| a `byte[]`, a `ReadOnlyMemory<byte>` | bytes |
| null | a 404, when its code says that it may: its type is `User?`, or a value that it returns may be null. If it says that it never is, that is a mistake: a 500, that is logged |
| nothing | what the exchange was told, or a 204 |
| a `Reply`, a `Reply<T>` | another status, and a value of any of these types if it has one (see below) |
| a `Task`, a `ValueTask` | the same, once it is over |

A query that has a name twice, `?role=user&role=admin`, has no one value for it: a proxy may look at the first and an application at the last. Nobody chooses here. It is a 400, by `TryGetQuery` too, unless the handler takes
them all: by an array, or by `exchange.Request.GetQueryValues("role"u8)`.

The code that does this is generated as the application is built, and nothing is looked up as it runs: it is what one would write, and it goes through trimming and native compilation. What it cannot do is an error of
the build (`EVHTTP001` and those that follow). So is `exchange => SaveAsync(exchange)`, that nobody would wait for, and `exchange => Reply.NotFound()`, that nobody would get: with its type, `(Exchange exchange) => Reply.NotFound()`, it
is the response.

### An exchange is of one request

The server uses its memory again for the next request, which may be somebody else's. So what a handler is given is its own, and stays with it: the exchange may be in a variable, and be given to other methods that you await.
What would have it outlast the handler, or be had by a thread that nobody waits for, does not compile:

```csharp
_last = exchange;                                  // EVHTTP007: a field has it for longer
_ = Task.Run(() => exchange.Response.Text("late"));         // EVHTTP007: a lambda that has it may be called later
_ = SaveAsync(exchange);                           // EVHTTP008: nobody waits for this
await Task.WhenAll(A(exchange), B(exchange));      // EVHTTP008: both would have it at once
```

Take what you need out of it first, which is yours to keep: a text, a value of JSON, `Body.ToArray()`. The same goes for `exchange.Request`, `exchange.Response` and a `WebSocketLink`.

```csharp
string agent = Encoding.ASCII.GetString(value);
_ = Task.Run(() => Count(agent));
```

Behind that, an exchange knows which request it is of. Should code that the compiler has not seen use one whose request is over, it gets an `ObjectDisposedException`, and never the next client's request.

### Headers and cookies

```csharp
app.MapGet("/orders", ([FromHeader("x-api-key")] string key, [FromCookie("session")] string? session) => ...);
```

They are what a parameter of the query may be, and refused for the same: a 400 without `x-api-key`, and a null without `session`, whose type says that it may be. Without a name between the parentheses, it is that of the
parameter. Only what is named is looked for: what else the client sent is not read, nor made anything of.

A header that comes in several lines is one, whose value is that of all of them with commas between, as HTTP has it. Of two cookies of the same name the first is taken: browsers send that of the more precise path first.

With the `Exchange`, and for the other way:

```csharp
app.MapPost("/login", async exchange =>
{
    ...
    exchange.Response.AddCookie("session", token, new() { MaxAge = TimeSpan.FromDays(30) });
});

app.MapGet("/me", exchange =>
{
    if (!exchange.Request.TryGetCookie("session"u8, out ReadOnlySpan<byte> token))
        exchange.Response.SendStatus(401);
    ...
});

app.MapPost("/logout", exchange => exchange.Response.DeleteCookie("session"));
```

A cookie is closed unless you open it, which is not so in ASP.NET Core: it is sent over TLS alone (`Secure`), scripts do not see it (`HttpOnly`), and what other sites ask comes without it (`SameSite`, `Lax`). In clear, a
browser takes one that is `Secure` from `localhost` and from nowhere else: elsewhere, `new() { Secure = false }`. The value may be any text, and comes back as it was. One that no browser would keep is an exception, rather than
a cookie that is never seen again.

A client may send any cookie that it likes. One that says who somebody is has to be such that nobody can guess it: a random number that your server knows, or something that it has signed.

### Another status than 200

A value is a 200, unless the exchange was told another status. A `Reply` says it with the value:

```csharp
app.MapPost("/users", (User user) => Reply.Created($"/users/{user.Id}", user)); // 201, and where it is
app.MapGet("/old", () => Reply.Redirect("/new", 308));
app.MapPut("/users/{id}", Reply<User> (int id, User user) =>
    id == user.Id ? Save(user) : Reply.Problem(422, "The id is not that of the path."));
```

There are `Ok`, `Created`, `NoContent`, `NotFound`, `Redirect`, `RedirectElsewhere`, `Problem`, `Html` and `File`, and `Of` for any other status. A handler that returns a value or a `Reply`, as the last one, says so before its parameters: `Reply<User>`.
C# does not make a reply of an interface by itself: an `IEnumerable<User>` goes by `Reply.Ok(users)`. For other header fields, take the `Exchange` too. A test may call the handler alone, and look at what it returns.

`Redirect` leads to a path of this site and to nothing else, so that a client may have a say in it, `/login?then=/orders`, without sending others to a site of its own. Another site is for `RedirectElsewhere`, by its whole
URI, that you choose.

### Pages and files

```csharp
var invoices = new DirectoryInfo("/srv/invoices");

app.MapGet("/", () => Reply.Html("<h1>Hello</h1>"));
app.MapGet("/invoices/{id}", (int id) => Reply.File(invoices, $"{id}.pdf", downloadName: $"Facture n° {id}.pdf"));
```

A text that a handler returns is plain: `Reply.Html` says that it is a page. What a client has had a say in is to be encoded before you put it there (`WebUtility.HtmlEncode`), or it could be a script.

`Reply.File` sends one file, as `MapFiles` does those of a directory: with its type by its name, a `304` to who has it already, and the part that is asked for. It is a 404 when there is none. With a `downloadName`, a browser
saves it by that name instead of showing it. Nothing of it is kept in memory; for the files of a site, `MapFiles` keeps the small ones. What is sent is in
the directory that you name, or below it: the name may be a client's, and `../secret` or `/etc/passwd` is a 404.

With the `Exchange`, that is `exchange.Response.Html(...)` and `await exchange.Response.SendFileAsync(...)`, which go with any status: `exchange.Response.Status = 404` before the page of an error.

### What is wrong

A problem is told in JSON, `application/problem+json`, as [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) has it. `exchange.Response.Problem(422, "...")` gives the same without a `Reply`:

```json
{"title":"Unprocessable Content","status":422,"detail":"The id is not that of the path."}
```

The server tells so what a client can put right itself, by the names that the client knows and never by those of your code:

| | |
|:--|:--|
| 400 | a parameter that is missing or is not what it has to be: `'id', in the path, has to be a whole number from -2147483648 to 2147483647.` An `enum` of up to 20 names has them listed |
| 400 | a body that does not read: `The body has a value of another kind than it should, at $.id` |
| 413, 415 | a body that is too long, or that does not say that it is JSON |

Any other error is its status alone. Why a handler failed is for the log, and a `RequestException` that you throw has a reason that nobody else reads.

## JSON

It is that of [Evariops.Formats.SimdJson](https://github.com/Evariops/Evariops.Formats), whose generator comes with this library. A type that is marked has its own code to be read and written, and follows the
attributes of System.Text.Json:

```csharp
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record User(int Id, string Name);

app.MapPost("/users", (User user) => ...);           // 400 when it does not read, or is null: `User? user` may be
app.MapPost("/import", async exchange =>
{
    User?[]? users = await exchange.Request.ReadJsonArrayAsync<User>(most: 16 * 1024 * 1024);
    exchange.Response.Json(users);
});
```

A body may have as many bytes as `MaxRequestBodySize` says (see below), unless `ReadJsonAsync` is told otherwise, and more is a 413. It has to say that it is JSON in UTF-8 (`Content-Type: application/json`), or it is a 415: a browser sends a form from any other site
without a question, and not this. To be read, it takes about ten times its length in memory, for that long and on that thread. Past 1 MB, that much is counted in
`MaxTotalBufferSize` meanwhile, and a request for which there is no room gets a 503.

## Compression

What the server writes itself, JSON and pages of HTML, is compressed as each client asks (`accept-encoding`): by Zstandard, Brotli or gzip, whichever it would rather have, and not at all for who takes none of them. Most browsers take
all three alike: they get gzip below 16 KB, which takes the least time, and Zstandard from there on, which makes less of JSON and of text in no more time. Who takes gzip and Brotli alike gets gzip below 64 KB, where it makes less than Brotli does, and Brotli from there on. A response of less than 256 bytes is left as it is, and nobody looks at what the client takes. Bytes of your own go by `exchange.Response.SendCompressed(type, bytes)` for the same, and by `Send` as they are.

Behind a proxy that compresses, or to spare the processor, `options.CompressesResponses = false` turns it off for the server.

**A response that has a secret beside something that a stranger may choose is better not compressed**, over TLS too: whoever sees how long it is, and has a browser ask it again and again with other guesses, finds the secret
bit by bit (that is BREACH, CVE-2013-3587). A page with a token in it that shows what was searched for is one. Cookies are `Lax` here unless you open them, which leaves most of such requests without a session;
where that is not enough, the handler says so before it responds:

```csharp
exchange.Response.MayBeCompressed = false;
```

## WebSockets

```csharp
app.MapWebSocket("/echo", async socket =>
{
    do
    {
        while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
            socket.Write(kind, message);
    }
    while (await socket.WaitAsync());
});
```

It is the same over each version of HTTP. Messages come whole, and the WebSocket ends with its handler. A client that asks for none is told so, and nobody has to look: a `426` over HTTP/1.1, a `400` over the others.

What the handler wants of the request it takes by parameters, as any other does. They are read before there is a WebSocket, and who sends something else gets a `400` and none:

```csharp
app.MapWebSocket("/chat/{room}", async (string room, [FromCookie("session")] string token, WebSocketLink socket) => ..., new() { MaxMessageSize = 64 * 1024 });
```

A route that has something else for who asks for none, or that has to refuse some, is one of GET: it looks at `IsWebSocket`, and opens it by `AcceptWebSocket`. The request is over from there on, so what is needed of it is
read before.

```csharp
app.MapGet("/live", async exchange =>
{
    if (!exchange.Request.IsWebSocket)
    {
        exchange.Response.Html(page);
        return;
    }

    using WebSocketLink socket = exchange.AcceptWebSocket();
    ...
});
```

What either may be told has the names of ASP.NET Core's `WebSocketAcceptContext`:

| | Unless you say otherwise | |
|:--|:--|:--|
| `KeepAliveInterval`, `KeepAliveTimeout` | 30 seconds each | a client that is silent for so long is asked by a ping whether it is there, and has so long to say anything |
| `DangerousEnableCompression` | false | compresses messages, for a client that takes that. It is dangerous where somebody else has a say in a message that has a secret |
| `MaxMessageSize` | 1 MB | a longer message ends the WebSocket. ASP.NET Core gives messages in pieces, and has no such limit |

## Files

```csharp
app.MapFiles("/files", "/srv/www");
app.MapFiles("/assets", "/srv/assets", cacheControl: "public, max-age=31536000, immutable"); // their names change with their contents
```

A browser keeps the files that it got, and asks each time whether they have changed: when they have not, it gets a `304` and no file. That is what `cache-control: no-cache` means, which is what is said by default. For files
that never change under the same name, `cacheControl` says that there is no need to ask. With `null` nothing is said, and browsers decide.

A client that has the beginning of a file may ask for the rest, and a player for the part that it is at (`Range`), one part at a time.

A file `app.js.br` beside `app.js` is what clients that take Brotli get in its place. Small files are kept in memory (`FileCache`), and are never behind the disk. Replace a file by renaming another onto it: one that is
written to while it is sent may arrive as a mix of both.

## Building a server

`new HttpServer()` is all that a small program takes, and `RunAsync("http://localhost:8080")` has it listen. One that is to be told more has a builder:

```csharp
await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("http://localhost:8080", "https://localhost:8443")
    .UseCertificate("site.crt", "site.key")
    .UseHttp3()
    .Configure(options =>
    {
        options.LogsRequests = true;
        options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
    })
    .Build();

app.MapGet("/hello", () => "Hello!");
await app.RunAsync();
```

| | |
|:--|:--|
| `Listen`, `ListenHttp2`, `ListenProxyProtocol`, `ListenHttp3` | where it listens |
| `UseCertificate`, `UseKeyExchanges` | its TLS (see below) |
| `UseHttp3`, `UseAwsLc` | what other libraries bring: `Evariops.Http.Quic` and `Evariops.Http.AwsLc` |
| `UseLogger`, `UseRouter` | where its log goes, and routes that it shares with another server |
| `Configure` | its settings, whose defaults will do for most: `HttpServerOptions` |

The order does not count. `Build` looks at all of it together, and an exception says what does not go with the rest and what to write: an address of `https://` without a certificate, or a certificate that no address would show.
From there on nothing of it can be changed: the server has none of these methods, and `options` that somebody has kept refuse to be.

Addresses are URLs:

| | |
|:--|:--|
| `http://localhost:8080` | this machine alone, by both its addresses |
| `http://*:8080` | whoever reaches it, by IPv4 and IPv6 |
| `http://10.0.0.1` | one address, and port 80 |
| `https://*` | over TLS, and port 443 |
| `http://127.0.0.1:0` | a port that is free, which `server.Addresses` tells. Not with `localhost`: it is two addresses |

Each serves HTTP/1.1 and HTTP/2. Over TLS a client chooses, unless `options.OffersHttp2` is false. In clear it begins to speak the one or the other, as the clients of gRPC do with HTTP/2, and is served so; nobody goes from one
to the other on the way. `ListenHttp2` is for HTTP/2 in clear and nothing else. A name that is not of this machine is refused.

Two servers may have the same routes, by `UseRouter`, where some addresses are to be told something else than the others: older clients on one, say, or other limits.

## Handlers do not block

On io_uring, a request is served by the ring that received it, which serves other connections too. A handler that awaits is fine; one that blocks its
thread (`Task.Result`, a contended lock, a synchronous call) keeps them all waiting. For such code, set `options.HandlersMayBlock`: the thread
pool runs it, a little slower.

`HttpServer.IsOnRings` tells what carries the connections, and `options.Transport` decides it. The default profiles of Docker and Podman refuse
io_uring: allow `io_uring_setup`, `io_uring_enter` and `io_uring_register` in one of your own, or the server runs on .NET's sockets.

## Limits

```csharp
.Configure(options =>
{
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(11);
    options.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
})
```

What Kestrel has too has its name and its value here:

| | Unless you say otherwise | |
|:--|:--|:--|
| `KeepAliveTimeout` | 130 seconds | how long a connection may be there without a request. Behind a load balancer, more than that one keeps its own, or a request may come as its connection ends |
| `MaxRequestHeadersTotalSize` | 32 KB, 1 MB at the most | the head of a request: a 431 past that. Large cookies need more |
| `MaxRequestLineSize` | 8 KB, 64 KB at the most | its target: a 414 |
| `MaxRequestBodySize` | 30,000,000 bytes, `null` for no bound | the body of a request, however its handler reads it: a 413. `exchange.Request.MaxRequestBodySize = ...` says otherwise for one request, before its body is read |
| `MaxConcurrentConnections`, `MaxConcurrentConnectionsPerAddress` | by the memory, see below | closed as they come |
| `MaxTotalBufferSize` | a quarter of the memory | see below. Kestrel has none |

Others are the same for everybody: a head has 30 seconds to come and 100 fields at the most, a body has to come at 240 bytes a second,
and a response over HTTP/1.1 to leave as fast, once it has had a minute.

## Memory

What clients leave with the server, as bodies that do not come whole and responses that they do not read, has a quarter of the memory of the process, all connections together (`MaxTotalBufferSize`). Past it,
a request whose body has no room gets a 503, and so does one whose large response would have to wait, whatever its handler gave. A response that has begun is cut: `WriteAsync` throws an
`IOException`, as it does for any client that is gone.

`MaxConcurrentConnections` follows that memory too: one connection for each 512 KB, and 1024 at the least. Tell it another number if your clients are many and say little.
One address has three quarters of them at the most, but for the proxies that you trust (see below).

## What the server tells

It writes on the standard error, unless it is told where: `UseLogger` takes any `ILogger`, of ASP.NET Core, of OpenTelemetry or of Serilog, and `null` for nothing.

```text
2026-12-30T18:13:01.297Z info  Listening at https://[::]:8443 (HTTP/1.1, HTTP/2, TLS by X25519MLKEM768, certificate of ECDSA P-384)
2026-12-30T18:13:03.209Z info  The TLS handshake with 10.0.0.7:36410 failed. The client has no post-quantum key exchange that the server takes.
2026-12-30T18:13:03.234Z error The handler of GET /fails failed, for 10.0.0.7:50798: the client got a 500
System.InvalidOperationException: ...
```

```csharp
.UseLogger(loggerFactory.CreateLogger("Evariops.Http"))
.Configure(options => options.LogsRequests = true) // see below
```

| | What | Level |
|:--|:--|:--|
| 1, 2 | each request, if `LogsRequests` is set | information |
| 14 to 18 | where it listens and that it stops; that io_uring is not to be had; the connections that had to be cut at the end | information, warning |
| 10 to 12 | a handler that failed, with the method and the path of its request and never the query, which may have secrets; a connection, or the server itself | error |
| 20 to 23 | a certificate that was renewed, that cannot be, or that nobody renews: when a fifth of its time is left or a month, once a day | information to error |
| 30 to 35 | clients that do not agree on TLS, that are one too many, or that were cut | information, warning |

Those of the last row are brought about by clients: the first of each reason has its line, and the others are counted, for one line a minute at the most. A client that leaves is no failure, and one that comes and
says nothing is not worth a line.

The standard error is written by a thread of its own, and nobody waits for it: when more than a thousand lines wait for whoever reads them, those that follow are lost, and counted. A logger of yours is called where
it happens, several at once: it is to be quick.

### Requests

With `LogsRequests`, each request has two lines, which are those of ASP.NET Core: the same words, the same names for what they are made of (`StatusCode`, `Path`, `ElapsedMilliseconds`...), and the numbers 1 and 2.

```text
2026-12-30T20:11:42.512Z info  Request starting HTTP/1.1 POST http://localhost:8080/users - application/json 21
2026-12-30T20:11:42.513Z info  Request finished HTTP/1.1 POST http://localhost:8080/users - 201 21 application/json 0.4127ms
```

They are within a scope that has the `ConnectionId`, the `RequestId` and the `RequestPath`, and so is what a handler logs by the same factory. Three things to know:

- The query is in them, as it is in those of ASP.NET Core. If your clients put secrets there, they are in your log.
- A path keeps its escapes when it has a line end or a control character among them. ASP.NET Core writes these as they are, and a client can write lines of its own.
- A client that has left before its response has a 499.

They cost more than most requests do, so they are off unless you set them. For another form, or to have the address of the client, `Served` is told of each request once it has its response. It is to be quick too:

```csharp
Served = (exchange, elapsed) => log.Write($"{exchange.Client} {exchange.Request.Verb} {Encoding.ASCII.GetString(exchange.Request.Path)} {exchange.Response.Status} {elapsed.TotalMilliseconds} ms"),
```

Whoever listens to .NET's metrics and traces, as the libraries of OpenTelemetry do, has these by the name `Evariops.Http`. When nobody does, they cost nothing that counts.

| Of the `Meter` | |
|:--|:--|
| `http.server.request.duration`, `http.server.active_requests` | the requests, by the names and the tags of OpenTelemetry |
| `evariops.http.active_connections` | the connections that are served |
| `evariops.http.refused_connections` | those closed as they came, for there were too many of `all`, or of one `address` |
| `evariops.http.failed_handshakes` | those of TLS, by reason: `handshake_failure` for a client that has nothing in common with the server, `protocol_version` for one that has not TLS 1.3, `certificate` for one that does not take the server's |
| `evariops.http.cut_connections` | those that the server cut, by reason |
| `evariops.http.total_buffer_size`, `evariops.http.total_buffer_size.limit` | what clients make the server hold, and what they may (see above) |

The `ActivitySource` has an activity for each request, within that of its client when it sends a `traceparent`. What a handler does goes on within it.

## Behind a proxy

```csharp
await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("http://*:8080")              // for proxies that speak HTTP
    .ListenProxyProtocol("http://*:8081") // for those that carry TCP
    .Configure(options => options.TrustedProxies = [IPNetwork.Parse("10.0.0.0/8")])
    .Build();
```

`Exchange.Client` tells then whom a request is of, and not which proxy it came by, and `Exchange.IsHttps` whether that client asked over TLS, though the proxy may ask in clear. The log, the metrics and the traces say the same.

| | A proxy that speaks HTTP | One that carries TCP |
|:--|:--|:--|
| Such as | nginx, HAProxy, Traefik, an ALB of AWS, a CDN | an NLB of AWS, HAProxy in TCP mode, the `stream` of nginx |
| It says whose a request is | by `X-Forwarded-For` and `X-Forwarded-Proto` | as the connection begins, by the PROXY protocol, version 1 or 2: it has to be told to |
| The connections of one address (`MaxConcurrentConnectionsPerAddress`) | the proxy may have as many as there are | those of each client are counted |

- **Name all your proxies, and nobody else.** Any client could say as much of itself.
- **A proxy that speaks HTTP has to be told to say it.** Out of the box, nginx and HAProxy leave both fields as the client wrote them, and a client is then whom it likes:

  ```nginx
  proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
  proxy_set_header X-Forwarded-Proto $scheme;
  ```

  ```haproxy
  option forwardfor
  http-request set-header X-Forwarded-Proto %[ssl_fc,iif(https,http)]
  ```

- **A proxy that carries TCP and does not speak the PROXY protocol is not to be named.** It does not see the requests: what a client writes in them of itself would be believed. If all its clients are too many for one address, raise
  `MaxConcurrentConnectionsPerAddress`.
- **Where the PROXY protocol is spoken, nothing else is.** A connection of anybody else is closed, and so is one that does not begin with it. What asks the server directly, as the probes of Kubernetes do, needs an endpoint of
  its own.
- `Forwarded` (RFC 7239) is not read: most proxies know nothing of it, and leave it as the client wrote it.

## TLS

```csharp
await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("https://*")
    .UseCertificate("site.crt", "site.key")
    .Build();
```

TLS is 1.3 and records are of AES-256-GCM, always. What is left to say is how clients may exchange keys, for that is what keeps closed all that they say. Unless it is told, a server takes what is post-quantum, and nothing else.

| `TlsKeyExchanges` | For | Needs |
|:--|:--|:--|
| `MLKem1024` | services that you run both ends of. Post-quantum by itself, as the NSA wants it (CNSA 2.0). No browser has it as it is installed | OpenSSL 3.5, or an up-to-date Windows |
| `X25519MLKem768` | browsers: Chrome and Edge from 131, Firefox from 132, Safari from 26 | the same, and .NET 11 |
| `PostQuantum` | both of these: what a server takes unless it is told otherwise | |
| `X25519` | clients that have nothing better, as those built on OpenSSL 3.4 or before. **What they say can be recorded today, and read once there is a quantum computer** | .NET 11 |

With [AWS-LC](#by-whose-algorithms), all three are there with .NET 10 and any OpenSSL.

```csharp
.UseKeyExchanges(TlsKeyExchanges.PostQuantum | TlsKeyExchanges.X25519) // older clients too
```

A client gets the first of the table that it has, and is asked for its key if it did not send it. One that has none is refused, and the log says why. A server does not start where one of those that it takes is not to be had, and
says which: `TlsKeyExchanges.PostQuantum.IsSupported` asks beforehand.

### Certificates

How the server signs is written in the certificate, and there is nothing to say of it. Three kinds are taken:

| The key of the certificate | |
|:--|:--|
| ECDSA on P-384 | what a public authority gives when it is asked for it, and all browsers take: `certbot --elliptic-curve secp384r1` |
| RSA of 2048 bits or more | the same, for who is given one. It signs by RSA-PSS |
| ML-DSA-87 | post-quantum, from an authority of your own: no public one gives them, and no browser takes them |

Any other is refused as it is read, P-256 among them, and the message says which it is. A server may have several, of any kinds and of any hosts:

```csharp
.UseCertificate("example.com.crt", "example.com.key")
.UseCertificate("example.org.crt", "example.org.key")
```

A client gets one of the host that it asks for, that it takes, and of those P-384 before RSA. One of ML-DSA is the first for who exchanges keys by `MLKEM1024`, and the last for the others: programs built on OpenSSL 3.5, as curl,
say that they take such a signature, and trust nobody who gives such a certificate. Where nothing but CNSA 2.0 will do, take `MLKem1024` alone, and give a certificate of ML-DSA-87 alone.

A client that comes back within two hours goes on with its session, with a new key and without the certificate, as long as the process is the same.

### By whose algorithms

Those are the system's OpenSSL, by .NET, unless the server is told otherwise. A library beside this one, `Evariops.Http.AwsLc`, brings those of AWS-LC, that take a new connection half as long, or less:

```csharp
.UseAwsLc()
```

Clients see no difference. [Its guide](../Evariops.Http.AwsLc/README.md) has what it brings, and what it takes on: the system does not renew it, as it does its OpenSSL.

### On your own machine

```csharp
.Listen("https://localhost:8443")
.UseCertificate(TlsCertificate.ForDevelopment())
```

It is a certificate for `localhost` that signs itself, of ECDSA on P-384. It is made the first time, and stays the same for a year: tell your browser to trust it, or curl, once.

```sh
curl --cacert ~/.local/share/Evariops.Http/localhost.crt https://localhost:8443/
```

On Windows it is in `%LocalAppData%\Evariops.Http`. No other machine takes it for anything: it is not for an application that others use.

## HTTP/3

It is of a library beside this one, `Evariops.Http.Quic`, which has QUIC in C#:

```csharp
.Listen("https://*")
.UseCertificate("site.crt", "site.key")
.UseHttp3() // the same port, of UDP
```

Browsers come to it once a response over TLS has told them where it is: the first of each connection does (`alt-svc`).

## Testing

```csharp
await using var app = new HttpServer(); // it need not listen, nor start
app.MapUsers();                         // your routes, by a method that Program.cs calls too
using HttpClient client = app.CreateClient();

Assert.Equal("User 42", await client.GetStringAsync("/users/42"));
```

The client is .NET's own, and asks through all of HTTP, by memory: there is neither a port nor a network. It keeps cookies, each client its own, and follows no redirection, so that a test sees where one leads. WebSockets go by
it too: `ClientWebSocket.ConnectAsync(new Uri("ws://localhost/ws"), client, ...)`. The limits and the log are those of the server; its limits of time are not looked at.

A handler may also be called alone: what it returns is a value, or a `Reply` that is equal to another that says the same.

## Stopping

`RunAsync` stops on Ctrl+C or SIGTERM; `StopAsync` does the same on demand. Nothing more is accepted, the connections that wait for a request
end, and the requests that run are answered. What still runs after `options.ShutdownTimeout`, 30 seconds by default, is cut.

Requirements: Linux, with the latest long-term kernel (6.18 today; io_uring takes 6.1 at the least), or Windows 11 24H2 or Server 2025, up to date; .NET 10 or 11. On Linux, OpenSSL 3.5 for TLS, unless `Evariops.Http.AwsLc` is there and
no certificate is of ML-DSA.
