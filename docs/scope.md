# Scope

Evariops.Http is a production-grade HTTP server for .NET that stays small and very fast. Its speed is not to be traded: a change that makes the
server slower than it was is not taken.

## Rules

- **It stands alone.** `Evariops.Http` is one library, that references .NET itself, the rings of Evariops.IO and the codecs of its responses: no
  ASP.NET Core, no framework. A test holds it to that.
- **No dependency is the goal.** What is managed is .NET itself and libraries of Evariops already. What is native goes one after the other (see
  below), and a test holds the list: it may only shrink. That is of the server. What comes in a library beside it, that nobody has to take, is another matter: AWS-LC is one.
- **Everything is .NET.** The tests, conformance suites, load tools and scripts of this repository are C#. None of them needs a container, another
  language or another repository. The vectors of Wycheproof are data, fetched the first time by the tests of AWS-LC, at the checksum that Go's database of checksums has for them.
- **Only what an application or a host needs is public**, and each change to it is declared (`PublicAPI.Unshipped.txt`).
- **What is hot allocates nothing per request**, and works on UTF-8 bytes. When a handler waits, .NET makes what it waits with, and the server next to nothing more.
- **It is for the systems of today**: Linux with the latest kernel that has long-term support (6.18, in December 2026), and the latest Windows (11 24H2 and Server 2025, or later). An older one may do, and nothing is done for it.

## What it covers

| Part | State |
|:--|:--|
| HTTP/1.1: strict parsing, chunks, pipelining, `100-continue`; HTTP/1.0 clients | there |
| HTTP/2, over TLS and in clear, flow control both ways, limits against floods | there. In clear, one port serves it and HTTP/1.1: the first 24 bytes of a client tell (RFC 9113, 3.3). `Upgrade: h2c`, which that RFC gave up, is not taken |
| HTTP/3, over a QUIC of our own | there, in a library beside the server (`Evariops.Http.Quic`); its table of headers is not used |
| WebSockets over HTTP/1.1, HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220), with `permessage-deflate` (RFC 7692) for who asks for it: `MapWebSocket`, `AcceptWebSocket` | there |
| Trailers in both directions, and with them gRPC over HTTP/2 and HTTP/3 | there; the messages of gRPC are the application's to cut and to code |
| TLS 1.3 with ALPN, `KeyUpdate` and sessions that go on, in C#, by key exchanges that are post-quantum, or by those of older clients for who asks for them (see below). No version before it | there; no early data (0-RTT), by choice |
| Routing by path and method, with parameters | there: the most precise route serves, whatever their order and their number. No constraint on a parameter, nor two in a segment. A path is one however its client writes it (RFC 3986, 6.2.2): needless escapes and segments of dots are gone before a route is looked for, and an escaped slash ends no segment. Empty segments stay, and a proxy in front may see that otherwise |
| Static files, with precompressed Brotli variants | there, those that are not kept in memory read piece by piece as their client takes them, or sent from the system's cache without being read; no index of a directory. Each has the type that the end of its name says, for what browsers and players know (`FileTypes`); another is `application/octet-stream`, and an application cannot add to them yet |
| Files that a client has already, wholly or in part: `ETag`, `Last-Modified`, the five conditions of RFC 9110 and `Range` | there (see below), one part at a time: who asks for several gets the whole file, as from ASP.NET Core |
| A cache of these files (`FileCache`), bounded, that the application drives | there (see below). It keeps those asked for last, not yet those asked for most |
| Compression of responses, Zstandard, Brotli and gzip, as the client would rather have it | there, for whole responses: JSON and pages by themselves, other bytes when the handler says so. Not for those written piece by piece |
| Saying all this in few lines, in the manner of ASP.NET Core's minimal APIs: `MapGet`, `MapFiles`, `Text`, URLs to listen to, and lambdas that take what they need and return their response | there, by code that is generated as the application is built |
| Responses of another status, and errors that say what is wrong, in JSON (RFC 9457): `Reply`, `HttpResponse.Problem` | there. The server explains what a client can put right, as a parameter or a body; a 404, a 405 or a 500 of its own is a status alone |
| Headers and cookies as parameters of a handler (`FromHeader`, `FromCookie`), pages and single files as its response (`Reply.Html`, `Reply.File`) | there |
| A request that cannot reach another: what a handler was given does not leave it (`EVHTTP007`, `EVHTTP008`), is of its request alone if it does (`Exchange`), and bodies are lent as spans, that nobody can keep; what it puts around its code, as an ambient user or a culture (`AsyncLocal`), is not around the next one; and what the server itself does for one later than now is done for that one, or not at all (`Claim`) | there, over each version |
| A connection that no thread waits for: what is done to it, by whichever thread, goes by one lane in the order that it came in (`Lane`). Who finds somebody there leaves what he has to do and goes his way, and nobody can wait for anything while he has his turn: C# does not compile that | there, over each version, in clear and over TLS |
| A server that no thread waits for either: who is connected, how many each address has, the keys of sessions and of certificates, the files that are kept, what is logged. What is looked up there is never changed, and another takes its place at once; what serves one at a time is there for each processor | there. A test reads the compiled code for locks and for what waits, and has the list of the three that are left: another process that makes the same certificate for development, a server that does not start until its address is free, and the last lines of a process that ends |
| A request that says two things at once, or that has a say in what is not its own: a value that the query has twice is a 400 unless a handler takes them all (`string[]`), a header in several lines has the value of them all, `Reply.Redirect` stays on the site, and `Reply.File` in its directory | there |
| Trying an application: a certificate for the machine where it is written (`TlsCertificate.ForDevelopment`), and a client without a network for its tests (`HttpServer.CreateClient`) | there |
| JSON, both ways, by Evariops.Formats.SimdJson | there, for whole bodies: neither a response that is written as its values come, nor lines of JSON |
| Listening, accepting, limits of connections, stopping without cutting a request | there |
| Clients behind proxies: who they are and whether they asked over TLS, by `X-Forwarded-For` and `X-Forwarded-Proto`, or by the PROXY protocol, versions 1 and 2 | there, from the proxies that the server is told to trust. Tried with HAProxy 3.4 and nginx 1.31. `Forwarded` (RFC 7239) is left out by choice: most proxies know nothing of it, and it would come as a client wrote it |
| Telling clients that HTTP/3 is there (`alt-svc`) | there with `UseHttp3`: the first response of each connection over TLS does, and not the others, which would cost its bytes each time |
| Telling a handler that its client has left, or was cut (`Exchange.ClientLeft`) | there, over each version. Over HTTP/1.1, a client that ends its side is taken to have left, and answered all the same if the handler goes on |
| A bound to what all clients together make the server hold | there (see below) |
| A server that is told all that it is before it is one (`HttpServer.CreateBuilder`), and says what does not go together | there: nothing of it can be changed later |
| Limits that an application sets, by the names of Kestrel (`HttpServerOptions.Limits`) | there, for those that applications differ by. The others are constants, most of them with the value that Kestrel has |
| Metrics and traces, by what .NET has for them and the names of OpenTelemetry | there |
| A log of what the server does, of what fails and of the clients that it refuses, by the `ILogger` of .NET, and on the standard error when it is given none | there. What clients bring about has a line a minute for each reason, whoever tries. For .NET 10, it takes a package that .NET 11 has in it |
| A log of requests, by the lines of ASP.NET Core and within the same scopes (`LogsRequests`) | there, for who asks for it. It has no address of the client, as that one has none. Whoever wants another form is told of each request (`Served`) |
| Connections on io_uring, by Evariops.IO.Rings.Network | there, and used wherever the system has it |
| Bodies that nobody copies, over each version of HTTP, in clear and over TLS | there, from 4 KB on, but for a few ("What is copied" below): what the server makes, what lasts and the files that it keeps are sent or encrypted from where they are, and a body is read where it came. 1 MB takes 16 % less of the processor over HTTP/2, and a JSON of 200 KB less than half of what it took |
| Connections on .NET's sockets, where io_uring is refused, as in a container by default | there, taken without being asked |

## What it leaves out

- Running ASP.NET Core applications (`IServer`, `HttpContext`, middleware).
- Being a proxy, a gateway or an HTTP client.
- Authentication, sessions and templates: an application brings its own.
- Systems other than Linux and Windows.

## What production needs, and is missing

- **Behind proxies**: the PROXY protocol is not read over UDP, before HTTP/3. What a proxy tells beside the address of the client, as its certificate, goes no further.
- **Methods**: those of RFC 9110 and `PATCH` have routes. Another, as `QUERY`, gets a 501 whatever the application would do, and `OPTIONS` is the application's to answer.
- **OpenAPI**: nothing describes the routes. The generator sees what their handlers take and return, and most statuses by the `Reply` that they make; attributes could say the rest.
- **WebSockets**: no subprotocol.
- **TLS**: no client certificate.
- **AWS-LC on Windows and arm64**: it was made on neither yet, which a release needs. The rest is tried there by the CI, on Linux and on Windows, on x64 and on arm64 (`.github/workflows/ci.yml`). No load was ever measured there.

## What a release waits for

- **Evariops.IO.Rings and Evariops.IO.Rings.Network on nuget.org.** Until then they are built from a clone of Evariops.IO beside this repository, or
  from where `RingsSource` says (`Directory.Build.props`), and neither a package nor a CI of this repository alone is possible.
- **ManagedCompressions after 0.6.0 on nuget.org**, whose gzip takes less time for what a server sends. It is built from a clone in the same way, `CompressionsSource`; the packages take its place once they are there.

The packages go together: `Evariops.Http.Quic` and `Evariops.Http.AwsLc` see the internals of `Evariops.Http`, and each takes that of its own version and no other (`src/SameVersion.targets`).

## What it still depends on

| What | For | How it goes |
|:--|:--|:--|
| OpenSSL 3.5, by `System.Security.Cryptography` | the algorithms of TLS | Those of AWS-LC, for who takes `Evariops.Http.AwsLc`. Certificates are still read by it. In C#, they would be another project: nothing promises that what .NET compiles takes the same time whatever the secret |
| CNG, by the same, on Windows | the same | as OpenSSL |
| libc (`statx`), and kernel32 with its like on Windows (`GetFileInformationByName`) | the cache of files, and those of the certificates | nothing: they are the systems themselves |

## The cache of files

`StaticFiles` keeps the small files that it reads in a `FileCache`: 64 MiB of them for each directory, none above 1 MiB, unless the application gives it one of its own.

```csharp
var cache = new FileCache(capacity: 256 << 20, mostPerFile: 4 << 20);
cache.Preload("/srv/www");
app.MapFiles("/files", "/srv/www", cache);
app.MapFiles("/images", "/srv/images", cache); // the same room for both
```

- **It is never larger than it was told to be.** What it counts is what it takes: the bytes of the files, their names, and 384 bytes for each. What is being read, or sent after it left, is not in it.
- **The file that nobody has asked for since the longest time leaves first**, and only as many as the next one needs. Who reads a file takes no lock and moves nothing: it writes on it when that was, by the
  second and by the files kept since. The order is made when a file has to leave, of 64 files at most each time: when more than those were asked for since the last one left, the oldest of these 64 leaves, which may not be the oldest
  of all.
- **It is driven while it serves**: `Capacity` may be changed, and what is too much leaves at once; `Preload` reads a file or a directory, and makes no other leave; `Remove` and `Clear` give memory back.
- **It says how it does**: `HeldBytes`, `Count`, `Hits`, `Misses` and `Evictions`. When as many leave as are read, what is asked for does not fit.
- **It is never behind the disk.** The kernel is asked whether the file is still the one that was read, once for all the requests that had come by then: whoever asks for it after a change has it as it is since. Nothing has to be
  removed because it changed.

What it does not do yet: weigh how often a file is asked for. A client that asks for every file once makes those leave that all the others want. Which file leaves is decided in one place (`RecencyOrder`), for that.

**On io_uring, nobody waits for the disk of another.** A ring serves many connections by one thread, and what a disk has to bring is read by the kernel while that thread serves the others:

- A file that is to be kept comes into the system's cache first, 64 KB after 64 KB, and is read from there. Of many clients that ask for it at once, one has it brought into memory, and the others are served once it is there: no thread waits for that, whoever serves them.
- A larger one leaves from the system's cache without being read, over HTTP/1.1 in clear (`sendfile`, 128 KB at a time): a client that takes its time holds nothing of ours. Over TLS and the other versions its bytes have to be
  seen: they are read by the ring, a piece ahead of the client.
- What the disk is asked for comes into memory that is counted with all that clients make the server hold: without room for it, the answer is a 503.
- To look a name up may still wait for the disk, where the system has forgotten the directory, and so may opening the file.

Where the thread pool serves (`HandlersMayBlock`, .NET's sockets), a thread waits for the first piece of a file, and nobody else does.

**A file is to be replaced by renaming another**, as deployments do. One that is written to while it is sent may arrive as a mix of both contents, and one that becomes shorter ends the connection.

## Windows

The server is the same, but for what the system has not, or does in another way:

- **Connections are those of .NET's sockets**: there is no io_uring, and nothing is said of that in the log. Windows does not tell how much of a response a client has taken: one that reads slowly has a time that goes by how much it is
  sent, where Linux has one for each piece that it takes. And Windows takes all of what it is given as soon as it has any room, be it 20 MB for a client that reads nothing: it is given 128 KB at once.
- **HTTP/3 has one socket**, where Linux shares the clients among several, and says nothing to routers nor hears them (ECN). Datagrams leave together (`UDP_SEND_MSG_SIZE`) as they do on Linux.
- **The cryptography of .NET is CNG**, which has ML-KEM and ML-DSA once Windows is up to date. AWS-LC is there too.
- **A file is known by what its volume calls it**: 64 bits on NTFS, 128 on ReFS, which Windows gives by one call and without opening it (`GetFileInformationByName`). Of a link, and of a file whose bytes a volume keeps once for
  several, it has to be opened.
- **A name is the same in capitals.** A file is kept once however its name is written, but routes are not looked for that way: `/Secret.txt` is no route of `/secret.txt`, and is the same file.
- **A path goes to Windows as it is written** (`\\?\`): `NUL` is no device, and `a.txt.` is not `a.txt`. A name with a colon has no file, for `a.txt::$DATA` would be one, nor has one with any of `\\ * ? " < > |`.
- **Who writes a new version may replace the file while it is sent**, as on Linux. At the very moment that somebody opens it, Windows may say that he may not: he tries again. One that is written to in place is seen to have changed once its writer closes it, for Windows says so no sooner.

## The versions of a file

A client that has a file asks whether it is still the same, and one that has the beginning of it asks for the rest. Both have to be told of any change, or they would go on with a file that is no more, or put two halves of
different ones together. So what matters is what the tag of a file is made of:

| | Its `ETag` |
|:--|:--|
| A file that the cache keeps | a hash of its bytes (XXH64), made once, when it is read. It is the same on each machine that serves the file, and its date has no part in it: an image of a container may give the same one to all its files |
| A larger one, which nobody reads whole | when it was modified and its size, much as nginx and ASP.NET Core do. Two versions of the same size and the same date are taken for one: `mostPerFile` may be raised for files like that |

- **Nothing is told that is not sure.** A file may be written twice within a second, and have the same date: until that second is over it has no `Last-Modified`, nor an `ETag` that is made of it.
- **The variant in Brotli is another version**, with a tag of its own, and its parts are of its own bytes.
- **A browser asks each time**, for `cache-control: no-cache` says so unless the application says otherwise. A response that has a date and nothing else is kept without asking for a tenth of its age, as browsers do (RFC 9111,
  4.2.2): a page that nobody touched for a year would be a month behind its next version.
- **Where ASP.NET Core differs from RFC 9110, this follows the RFC**: `If-None-Match` takes a weak tag, which some proxies make of ours; `If-Match` goes before `If-Unmodified-Since`; `If-Range` takes the very date
  that was given and no later one; and a range in another unit than bytes is not one.
- **Of a file without a byte there is no part**: who asks for one gets a 200, and nothing, rather than a 416.

## The TLS in C#

TLS 1.3 (RFC 9846) and no version before. `ServerHandshake` does no input nor output: it takes the messages of a client, gives those of the server and the
secrets, and is made to serve QUIC (RFC 9001) as well as TCP. QUIC needs those secrets, which neither `SslStream` nor the `TlsBufferSession` of .NET 11 gives.
`TlsPipe` carries it over TCP, then opens and makes the records of the connection.
The algorithms are those of `System.Security.Cryptography`, that .NET has from the system's OpenSSL, 3.5 or later, or those of AWS-LC (`TlsCryptography`). Whose they are is told to a server, and each of its connections has them of one: the
handshake, the records and the packets know neither.

TLS 1.3 has two matters agreed on apart, and so are they here. **How keys are exchanged is for the server to say** (`UseKeyExchanges`): it is what keeps closed all that goes over it. Unless it is told, that is by what is post-quantum,
and nothing else. **How the server signs is what its certificate says**, by its key: there is nothing to add to that.

| Key exchange, the best first | | .NET |
|:--|:--|:--|
| `MLKEM1024` | for services that one runs both ends of. It is the one size of ML-KEM by itself that BoringSSL, NSS, Go, OpenSSL, AWS-LC, s2n, rustls and GnuTLS all have | 10 or later |
| `X25519MLKEM768` (RFC 10024) | for browsers | 11, the first to have X25519; 10 with AWS-LC |
| `X25519` | for clients that have nothing post-quantum, as those of OpenSSL before 3.5. What they say can be recorded, and read by a quantum computer later | the same |

| Certificate, the best first | |
|:--|:--|
| ML-DSA-87 | post-quantum, of one's own authority |
| ECDSA, P-384 | what browsers take |
| RSA, of 2048 bits or more | the same, for who has no choice. It signs by `rsa_pss_rsae_sha256` |

A client gets the best key exchange that both have, whatever it would rather have, and is asked for its key if it did not send it. It gets a certificate of its host that it takes, and that signs best, with one exception. **A certificate of
ML-DSA goes first to who exchanges keys by `MLKEM1024`, and last to the others**: whatever is built on OpenSSL 3.5, as curl, says that it takes a signature of ML-DSA, and trusts nobody who gives such a certificate. Who is set up for one
has that key exchange too, or takes no other signature.

`MLKEM1024` alone, with a certificate of ML-DSA-87 alone, is the CNSA 2.0 profile of the NSA: what is asymmetric in it is post-quantum, and nothing else is taken. AES-128, P-256 and the versions before TLS 1.3 are never taken. RFC 9846
would have a server take AES-128-GCM and P-256 as well, unless a profile says otherwise (9.1): this one does.

What follows, in December 2026:

- **A server that has several is as good as each client.** Who lies between a client and the server cannot lead it to a lesser one unseen, for the server signs
  all that was said; but a signature of P-384 or of RSA is one that a quantum computer would forge. Where nothing but CNSA 2.0 will do, the server is given that alone, and the
  client takes nothing else.
- **No browser has CNSA 2.0.** They offer `X25519MLKEM768`. Firefox 162 adds `MLKEM1024` with `security.tls.enable_mlkem1024`, and takes no signature of ML-DSA: it gets that key exchange, with a
  certificate of P-384. No public authority gives one of ML-DSA either; one of one's own does.
- **Nor does Cloudflare**, to a server behind it: its groups are X25519, P-256, P-384, P-521 and `X25519MLKEM768`. `X25519MLKem768` is within its reach.
- **Without `X25519`, the browsers that have it alone are refused**: those before Chrome and Edge 131, Firefox 132 and Safari 26. By what Cloudflare counts, that is over a quarter of
  the traffic of browsers.
- **What browsers have signed is not post-quantum.** What is recorded today stays closed to a quantum computer of tomorrow; one that existed could pass for the server. Merkle
  Tree Certificates are to settle that for browsers, from early 2027 on.
- **ANSSI and BSI advise a hybrid** for the key exchange, for as long as ML-KEM is young: `X25519MLKEM768` is one, and by `MLKEM1024` a flaw found in ML-KEM would be enough. The NSA asks
  for none.

**A server has as many certificates as its hosts take**, and a client gets one by the host that it asks for (SNI, RFC 6066):

- A certificate of that host goes before any other; of those, the one that signs best, as above; and of those, one that names the host before one that has a star for it. A
  star is one label, the first (RFC 9525, 6.3). The hosts are those of the certificate itself (`subjectAltName`): there is nothing to configure.
- A client that names no host, or one that no certificate is of, gets the first that was given of those that sign best for it. Whether that will do is for the client to say.
- Requests are not held to the host of their connection: the same router serves them all.

**A certificate is renewed without a restart.** The server looks at the files every 10 seconds, and takes what they have become once they have been left alone from one look to the next, for a certificate and its
key are not written at the same time. Links are followed, as those of certbot and of Kubernetes.

- Open connections go on. A handshake ends with the certificate that it began with, and whoever comes next gets the new one.
- Files that are wrong change nothing: the certificate from before stays, the log has a line for it, once, and the server tries again. One that nobody renews has a line a day, from the last fifth of its time on, or the last month.
- The sessions of a certificate end with it: a client makes a whole handshake, and sees the new one. The kind of its key does not change, and the hosts may: one of another kind is refused, and that from before stays.
- `TlsCertificate.Renew` does it at once, for who would rather not wait and for hosts of `HttpEngine`, that have no server to look for them.

**A client that comes back goes on with its session** (RFC 9846, 4.7.1): the server shows no certificate and signs nothing, and by CNSA 2.0 it sends 1.8 KB in the place of 13.8.

- There is a new exchange of keys each time, by one that the server takes, so who learns the secret of a session later reads nothing of its connections.
- Nothing is taken before the handshake (0-RTT): who hears it could say it again, and the profile of the NSA forbids it.
- The server keeps no session. Each client has its own, sealed by a key that never leaves the memory of the process, and that changes every two hours. By choice, nothing shares
  that key: behind a balancer, or once the server has started again, a client makes a whole handshake.
- A session lasts two hours, as those of OpenSSL do. One may follow the other for a day: then the server proves who it is again.

HTTP/3 has all the same.

## What is copied

The rule is that nothing is: what the server makes is written where it leaves from, and what lasts is sent or encrypted from where it is. Memory that is on its way belongs to nobody else until it has left, though the
request be given up or the connection over, and counts for what the server holds until then. Six things are copied, once each:

- **What a handler gives as a `ReadOnlySpan<byte>`** (`Send`, `Write`): nobody may keep it once that has returned. Over HTTP/1.1 and TLS it is encrypted before that, and not copied.
- **What is short.** Below 4 KB over HTTP/2 and HTTP/3, a copy costs less than to send one piece more. HTTP/1.1 in clear sends its pieces by the kernel itself, which is dearer: a copy is made below 16 KB on io_uring, where
  what is short leaves with what else there is, and below 64 KB on .NET's sockets.
- **A body that lasts, over TLS, when the cryptography is .NET's.** A record is encrypted with a byte more behind its text, which .NET wants in one piece, and what lasts is not written to. What the server makes has room for that
  byte, and AWS-LC takes a text in two pieces.
- **A packet of QUIC**, which is put together from the frames that it holds. To encrypt so few bytes from several places gains nothing over that.
- **A body that comes over HTTP/2 or HTTP/3**, from the frames that it is cut into to the memory where it is read. Over HTTP/1.1, the kernel writes a large one where its handler reads it.
- **A large JSON that is compressed**, which is joined for that.

## What clients can make the server hold

Each connection has bounds of its own: how large a head, a body or a message may be, how many requests run at once, how much of their responses waits. A thousand clients that each stay
below them could still fill the memory, so there is a bound for all of them together.

- **What is not whole, and what is not taken, counts for all**: hellos, heads, bodies and messages on their way, responses that their client does not read, requests of HTTP/2 and HTTP/3 that run.
  Together they have a quarter of the memory that the process may use, and 16 MB at the least, or what `MaxTotalBufferSize` says. In a container, .NET takes that memory to be three quarters of the limit.
- **Past it, who asks for more is refused, and the others are served.** Over HTTP/1.1 that is a 503, and the connection ends; over HTTP/2 a 503, `REFUSED_STREAM` or
  `ENHANCE_YOUR_CALM`; over HTTP/3 a 503 or `H3_EXCESSIVE_LOAD`; on a WebSocket the code 1013; in a handshake `internal_error`. A response that has begun is cut. The first 16 KB of a connection are not counted: whoever asks for little does not feel it.
- **Once three quarters of it are taken, patience is short**: a client that takes nothing of its response, or sends nothing of its body, has 5 seconds in the place of 60.
- **A body has to come at 240 bytes a second**, over each version of HTTP, after its first 5 seconds, and is not waited for after 60 of silence.
- **A body has memory for what has come of it, and not for what its client says.** It gets eight times that at the most, for it not to be copied again each time that there is more, and that counts as if it had come. Once there
  is no room for so much, it has that of what came.
- **A body that nobody reads is dropped, and the connection goes on**, as HAProxy does: when a handler has answered without it, or has given up waiting for the rest. It costs no more than one that is read: it has to come at the
  same speed, and past `MaxRequestBodySize`, and 256 KB at the least, the connection ends. A client that waits to be told before it sends (`100-continue`) is not told to, and its connection ends too.
- **A response takes the time that its client needs.** One that takes nothing for a minute is cut, and over HTTP/1.1, so is one that has had a minute and takes less than 240 bytes a second: over the others, a client may
  leave a response for later, and go on with the rest. The kernel tells what was taken: what that of the
  client has acknowledged. It is asked once a second, and only of a client that keeps the server waiting.
- **A WebSocket may be silent for as long as it likes, and has to be there**: it is asked by a ping after 30 seconds, and ends after 30 more without a word, unless its handler says otherwise.
- **A client that is gone is found in two minutes**: one whose machine lost its power or its network never says so. After a minute without a word the kernel asks it, three times, and a handler that waits for it learns that it
  has left. One that is there and has nothing to say is not concerned.
- **The last files that the process may open are not for connections**, a sixteenth of them (`ulimit -n`, on Linux). .NET ends the process when it has none left for a thread: 1,300 clients that stay were the end of a server that
  had 1,024. The kernel keeps those that come then, and they are served as others leave. The log says so, once a minute.
- **The kernel holds little for who does not read**: 128 KB of a connection that are not on their way yet (`TCP_NOTSENT_LOWAT`), where it would take megabytes. A container pays for that memory too, so a
  connection whose client does not read counts for 128 KB more than its response.
- **What comes and is not looked at stops at 64 KB** for each connection, and the kernel makes its client wait. What a client sent is forgotten as soon as its last response is written.
- **Who abuses the protocol is cut at once.** Who only got something wrong has the time to read why.
- **A frame costs what its bytes do**, however many requests run beside it: thousands of settings in one are gone through once for all the streams.
- **What comes behind a body has the bounds of a head**, 100 fields and 32 KB, or 16 KB over HTTP/1.1. Past them the request gets a 431, and over HTTP/2 and HTTP/3 the others go on.

`MaxConcurrentConnections` is one for each 512 KB of that same memory, and 1024 at the least, unless it is told otherwise. Many more are fine where clients say little, as on WebSockets.
A large `Backlog` is not: what a connection sends before it is accepted stays in the kernel, where nothing here can count it. In a box of 1 GB, 4096 of them were too many, and the 512 of the
default are not.

One address has three quarters of those connections at the most, or as many as `MaxConcurrentConnectionsPerAddress` says. One of IPv6 counts with all those of its network of 64 bits. That leaves places to the others when a
client wants them all, and does nothing against one that has many addresses. **Behind a proxy, all clients come from one address**. One that speaks
HTTP is to be named in `TrustedProxies`, and may have as many as there are. One that carries TCP says whose each connection is at an address of its own (`ListenProxyProtocol`), and those of each client are counted. One
that carries TCP and says nothing is not to be named, for then its clients could say what they like: `MaxConcurrentConnectionsPerAddress` may be raised.

## The QUIC in C#

`Evariops.Http.Quic` carries HTTP/3: version 1 (RFC 9000, 9001 and 9002), the server's side alone, with the TLS above, and without a native library. It is a
library beside the server, which it knows and which does not know it: who has no use for HTTP/3 does not take it. `ListenHttp3` is its own to give.

| Part | State |
|:--|:--|
| Packets: their headers, several in a datagram, their numbers; how they are protected, and the keys that change under way; Retry, other versions, connections that were forgotten | there and tested, also with the QUIC of OpenSSL as a client |
| A connection: its frames, the handshake over them, and sessions, its streams and what each end may send, what came and what is told of it, the names of the client, its end | there and tested, without a network nor a clock: datagrams go in and out by calls. HTTP/3 is served over it so |
| Losses (RFC 9002), how much is on its way at a time (CUBIC, RFC 9438, with the beginning of RFC 9406) and at what pace, and what else takes time: a client that has gone, a handshake that does not end, keys and names that are forgotten | there and tested, over paths that lose, delay and mix up what they carry, in a time that is made up; and with curl and OpenSSL, with datagrams that are lost for good |
| Another address of the client, and somebody else who says that he is the client (RFC 9000, 9); what routers say (13.4) | there and tested, with clients that move at any moment over the same paths; and over the loopback, with the QUIC of OpenSSL behind a relay |
| UDP, by io_uring where the system has it and by .NET's sockets elsewhere, as `HttpServerOptions.Transport` says: several ports at an address, that the kernel shares the clients among, and up to 64 KB of datagrams by one call; clients that have to show that they are at their address when many come at once | there and tested over the loopback, both ways, with the QUIC of OpenSSL, curl and Firefox as clients |
| Handlers run by the ring that received their request, as for HTTP/1.1 and HTTP/2, unless they may block | there and tested |

- **.NET's own client of HTTP/3 will not connect to it.** `HttpClient` takes libmsquic too, whose 2.6.5 has no ML-KEM: it offers X25519 and the curves of NIST, of which `X25519` alone is taken, where a server is told to take it.
  Browsers have `X25519MLKEM768` over QUIC as over TCP.
- **Until a client has shown that it is where it says, it is sent three times what came at the most**, and nothing of the application comes or goes before the handshake is over: what
  comes too early is dropped, and the client sends it again.
- **A client that says that it has what it never got is refused**: it would be sent more than its path takes. Now and then a number is given to no packet, which nobody can tell beforehand (RFC 9000, 21.4),
  and a client that says so of that one is found out.
- **What a handler writes is copied, up to 512 KB of a connection**, for it to go on at once: past that it is lent, and who wrote it waits until the client has it. What the server made itself is not copied: it is handed over, and
  goes back to its pool once the client has it.
- **A connection follows its client to another address**, as when a router has given it another port: the client has to show that it is there, is sent little until it has, and what
  went to where it was is told again. One that goes elsewhere during its handshake gets another connection. It is told all the same not to move of its own will, from one network to
  another: it has no other name to use there, and who watches both would know it again.
- **Routers that fill up are heard before they drop anything** (ECN), on io_uring: a mark of theirs slows a connection down as a loss does, and nothing has to be sent again. .NET's
  sockets neither tell what datagrams are marked with nor mark them. Where marks are lost on the way, or changed, none is made any more.
- **On a host that has several addresses, a client is answered from the one that it speaks to**, on io_uring. .NET's sockets do not let that be said, and the system chooses: an endpoint
  is to listen there to each address that clients use, and not to "any".
- **The thread that receives answers what is short, and leaves the rest to the thread pool**: one client that is sent much does not keep the others of its port waiting, nor on io_uring
  the connections of its ring. On io_uring it serves the requests before that, so that those which came together are answered together, and it keeps the times of its connections: no other thread is woken for either.
- **A client does not hear that the server has restarted**: what would end its connection at once is made by a key of the process that had it. It finds out once nothing answers.
- **Datagrams are as large as the path takes** (RFC 8899). Each path takes those of 1,200 bytes, which all begin with. Once a client has been sent ten full ones, a larger one leaves that holds nothing, and when the client has
  it, those that follow are as large: 1,452 bytes over most of the Internet, 8,952 over the networks of data centres, 16,200 to a client, or a proxy, on the same machine. What does not get there is given up after three
  times, and tried again after ten minutes. When the large ones are lost three times in a row, or nothing is heard of them, the small ones are taken again, as they are to a client that has moved to another host.
- **How much of a path is used is a test**, not a measure: over the simulated ones that lose nothing by themselves, from 1 Mb/s to 1 Gb/s, one response has about nine tenths of it, or more, once
  it is under way. Where one packet in a thousand is lost for no reason, CUBIC gets much less, as it does for TCP.
- **A packet that was made up costs an exception**: the AES-GCM of .NET has no other way to say that one does not open. A packet for a connection that there is not costs nothing.

## What the suites of others say of it

The tests of this repository are its own, in C#. In December 2026 the suites that others have for servers were run against this one, once, by hand and from outside of the repository, on
io_uring and on .NET's sockets. What they found wrong is mended, and has a test here.

| Over | Suite | Result |
|:--|:--|:--|
| HTTP/3 | h3spec 0.1.15: what a server has to refuse, in QUIC, TLS, HTTP/3 and QPACK | the 85 cases that apply, as browsers do and by CNSA 2.0; the other one is of 0-RTT. It was given post-quantum groups: as published, it offers none |
| | quic-interop-runner, on io_uring, with the clients of AWS (s2n-quic), Cloudflare (quiche), Google (Chrome), Mozilla (neqo), of ngtcp2 and of quic-go | 86 of 87 scenarios. In the other one, quiche's demonstration client loses the end of a request that it could send a part of only |
| | http3_test, of quiche | 37 of 53. Of the others, 13 want a response of status 400 to a request that is malformed, where its stream is reset, as RFC 9114 has it (4.1.2); one wants `$GET` to be malformed, which RFC 9110 lets a method be; one wants fields without a limit; and one is of who comes first, and has no steady result |
| | qifs: blocks of QPACK by four encoders, without a table | 25,088 of 25,088 |
| HTTP/2 | h2spec, strict, in clear and over TLS | 146 of 147; it skips the other one |
| | http2-conformance-tests | 134 cases, written after the server of Node.js: 117 as they are, and the others are right too by RFC 9113, looked at one by one |
| | hpack-test-case: blocks of HPACK by six encoders, in 13 ways | 43,875 of 43,875; 31 stories want a larger table than this server has |
| | The interop client of gRPC, in clear and over TLS | 28 of 28 |
| | MadeYouReset (CVE-2025-8671) | none of its six ways in |
| HTTP/1.1 | Http11Probe | 206 of 206, and 55 that are not scored |
| | h1spec, that of Dropseed and that of uWebSockets | 33 of 33, twice |
| | http-conformance, of CISPA: 106 rules on responses | no requirement is broken; most rules are on fields that are the application's |
| | The requests of AWS (http-desync-guardian), Node.js (llhttp), and the attacks that the HTTP Garden found in other servers | nothing is taken for another request than it is. Codings of the body other than chunks are refused, as RFC 9112 lets a server do |
| | HTTPWookiee, Smuggler | nothing but what this server refuses and might take, as two spaces in the first line |
| WebSockets | Autobahn | 493 of 517. The 24 others send messages of more than 1 MB, which is the most here unless a handler says otherwise; with more room, they go through |
| TLS 1.3 | BoGo, that of BoringSSL, over TCP and over QUIC. It was given these algorithms in the place of its own | 1,321 tests are for a server of TLS 1.3, and four fifths of them want what this one has not: clients with a certificate, ECH, other algorithms, 0-RTT. Of the others, 175 of 249 as browsers do (`X25519MLKEM768`, P-384) and 195 of 277 by CNSA 2.0 (`MLKEM1024`, ML-DSA-87), the one that asks for it by name among them. Those left were looked at one by one: they want an older version, another algorithm, an extension that is not known here, another alert, or what BoringSSL wants and RFC 9846 does not |
| | tlsfuzzer: the 32 scripts of its TLS 1.3 that apply to what browsers do, and 31 to CNSA 2.0 | 2,161 cases as browsers do and 1,768 by CNSA 2.0. The others want an algorithm or a version that is not here, or a message longer than there is room for, but for 34: 17 want a second hello to be compared with the first extension by extension, 11 want a session for a client that does not say how it would go on with one (4.7.1), 3 want a second `change_cipher_spec` to be refused, which is to be dropped (5), and 3 miss the alert that they want, which comes while they still send |
| | TLS-Anvil, as browsers do: its client has no CNSA 2.0 | 114 of 121. Two want AES-128-GCM and P-256, two want a `KeyUpdate` to be answered at once and not before the next data (4.7.3), and in three its client fails, or sends an empty list of groups |
| | Wycheproof: AES-GCM, HKDF, HMAC, X25519 and ML-KEM, right, wrong and odd, by .NET and by AWS-LC | all 2,085. They are among the tests here (`Evariops.Http.AwsLc.Tests`) |
| | testssl.sh, as browsers do and by CNSA 2.0 | TLS 1.3 alone, one key exchange, and none of the known attacks |

Two things are not covered. The suites for caches and proxies (cache-tests, Co-Advisor, VTest) have nothing to ask of an origin server. And the clients of QUIC that offer no post-quantum
exchange of keys are refused, as any that has none: those of Meta, Alibaba and LiteSpeed, kwik, quinn and that of Go.

## Layout of the repository

| Path | Contents |
|:--|:--|
| `src/Evariops.Http` | the server, one folder for each namespace |
| `src/Evariops.Http.Quic` | HTTP/3 over UDP: QUIC |
| `src/Evariops.Http.AwsLc` | the cryptography of AWS-LC, for a server that is told so |
| `tests/Evariops.Http.Tests` | the engine alone, over connections in memory with a clock that the tests move; and the whole server over the loopback (`Server`), each test on io_uring and on .NET's sockets. HTTP/3 is asked by the QUIC of OpenSSL. Once a connection is over, none of its secrets is found in the memory of the process |
| `tests/Evariops.Http.AwsLc.Tests` | the binding of AWS-LC: known vectors, beside .NET; keys in every form that they come in; secrets and signatures that never come twice; many connections at once, and one that ends while it is used; what is asked wrongly, and whether it stays in the memory that it is given, gives back what it takes and leaves no key there, nor a secret in the registers; a library that is missing, is none or is of another version |
| `tests/Evariops.Http.Conformance` | RFC 9110, 9112, 9113, 7541, 9114, 9204, 6455, 9846, 9000, 9001 and 9002, case by case and section by section, over connections in memory; and what no client would notice: that no nonce comes twice under a key, that what is to be chance is, and that no key is used for longer than it is sure |
| `tests/Directory.Build.props` | what they have in common; with `-p:Aot=true`, `dotnet test` has them made native and runs that, on .NET 11. Only what looks into assemblies and the fields of types is left out, and the generator, which is the compiler's |
| `tests/Evariops.Http.Resilience` | slow, broken and hostile clients by the thousand, what each can make the server hold, stopping among requests |
| `samples/WebServer` | a small application that shows each part, a file for each. `samples/WebServer.Tests` asks it by `CreateClient`, as the tests of an application would |
| `bench/Evariops.Http.Crypto.Bench` | what each call to the cryptography costs, by .NET and by AWS-LC |
| `bench/Evariops.Http.Server.Bench` | what a request costs the server, with either |

Still to come, each of them in C#:

| Path | Contents |
|:--|:--|
| `fuzz/Evariops.Http.Fuzz` | the parsers: heads, chunks, HPACK, frames, WebSockets |
| `bench/Evariops.Http.Bench` | the load generator, and the comparison of a change with the code before it |
