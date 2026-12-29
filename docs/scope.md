# Scope

Evariops.Http is a production-grade HTTP server for .NET that stays small and very fast. Its speed is not to be traded: a change that makes the
server slower than it was is not taken.

## Rules

- **It stands alone.** `Evariops.Http` is one library, that references .NET itself, the rings of Evariops.IO and the codecs of its responses: no
  ASP.NET Core, no framework. A test holds it to that.
- **No dependency is the goal.** What is managed is .NET itself and libraries of Evariops already. What is native goes one after the other (see
  below), and a test holds the list: it may only shrink.
- **Everything is .NET.** The tests, conformance suites, load tools and scripts of this repository are C#. None of them needs a container, another
  language or another repository.
- **Only what an application or a host needs is public**, and each change to it is declared (`PublicAPI.Unshipped.txt`).
- **What is hot allocates nothing per request**, and works on UTF-8 bytes.

## What it covers

| Part | State |
|:--|:--|
| HTTP/1.1: strict parsing, chunks, pipelining, `100-continue`; HTTP/1.0 clients | there |
| HTTP/2, over TLS and in clear, flow control both ways, limits against floods | there |
| HTTP/3, over .NET's QUIC | there, where the native library libmsquic is installed; its table of headers is not used, and its speed was not looked at yet |
| WebSockets over HTTP/1.1, HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220), with `permessage-deflate` (RFC 7692) for who asks for it | there |
| Trailers in both directions, and with them gRPC over HTTP/2 and HTTP/3 | there; the messages of gRPC are the application's to cut and to code |
| TLS 1.2 and 1.3 with ALPN, by the system's OpenSSL | there |
| Routing by path and method | there, minimal |
| Static files, with precompressed Brotli variants | there; no `ETag`, `Last-Modified`, `Range` nor conditional requests |
| Compression of responses, Brotli and gzip | there, for whole responses; not for those written piece by piece |
| Listening, accepting, limits of connections, stopping without cutting a request | there |
| Connections on io_uring, by Evariops.IO.Rings.Transport | there, and used wherever the system has it |
| Connections on .NET's sockets, where io_uring is refused, as in a container by default | there, taken without being asked |

## What it leaves out

- Running ASP.NET Core applications (`IServer`, `HttpContext`, middleware).
- Being a proxy, a gateway or an HTTP client.
- Authentication, sessions, templates, and JSON: an application brings its own.
- Systems other than Linux, for now.

## What production needs, and is missing

- **Observability**: no log, metric nor trace. `HttpServerOptions.Failed` tells of a handler that fails once its response has begun; one that fails
  before gives a 500, and nobody knows why.
- **Settings**: the transport, the connections, the backlog and the time to stop can be set; every other limit and delay is a constant.
- **The end of a request**: a handler is not told that its client has left.
- **Paths**: percent signs and dot segments are not normalized before routing.
- **WebSockets**: no subprotocol, no ping of the server's own: a peer that vanished without a word is never noticed.
- **Slow bodies over HTTP/2**: a client that sends nothing at all is cut after 60 seconds, one that sends a byte now and then is not, as it is over
  HTTP/1.1 and HTTP/3.
- **HTTP/3**: a browser comes to it once a response has told it where it is (`alt-svc`), and handlers have to add that field themselves.
- **TLS**: one certificate for each endpoint, read once: no renewal without a restart, no choice by name (SNI), no client certificate.

## What a release waits for

- **Evariops.IO.Rings and Evariops.IO.Rings.Transport on nuget.org.** Until then they are built from a clone of Evariops.IO beside this repository, or
  from where `RingsSource` says (`Directory.Build.props`), and neither a package nor a CI of this repository alone is possible.

## What it still depends on

| What | For | How it goes |
|:--|:--|:--|
| libmsquic, by System.Net.Quic | HTTP/3 | A QUIC of our own over Evariops.IO.Rings, behind `IQuicConnection`: all that the engine asks of one. System.Net.Quic is there until then |
| OpenSSL 3, called directly | TLS | A TLS that is .NET's or ours, below |
| libc (`statx`) | the cache of files | nothing: it is Linux itself |

QUIC does its handshake by TLS 1.3, and needs the secrets that come out of it. OpenSSL gives them from 3.5 on, which would trade a native library for
a newer one. A handshake of TLS 1.3 in C#, over `System.Security.Cryptography`, needs none, and could serve TCP too: it is the first thing to write.
.NET still calls the system's OpenSSL for its cryptography on Linux, but that is a dependency of .NET, and whatever version it finds will do.

For TLS over TCP, .NET 11 has `TlsBufferSession`, which works on bytes as `TlsPipe` does. It is experimental, .NET 10 does not have it, and it gives no
secret to QUIC. TLS 1.2 stays with one of the two for as long as clients need it. Whatever takes the place of the direct calls is to be measured against
them first.

## Layout of the repository

| Path | Contents |
|:--|:--|
| `src/Evariops.Http` | the server, one folder for each namespace |
| `tests/Evariops.Http.Tests` | the engine alone, over connections in memory with a clock that the tests move; and the whole server over the loopback (`Server`), each test on io_uring and on .NET's sockets. Those of HTTP/3 are skipped without libmsquic |
| `tests/Evariops.Http.Conformance` | RFC 9110, 9112, 9113, 7541, 9114, 9204 and 6455, case by case and section by section, over connections in memory |
| `tests/Evariops.Http.Resilience` | slow, broken and hostile clients by the thousand, what each can make the server hold, stopping among requests |
| `samples/WebServer` | the smallest server that shows each part |

Still to come, each of them in C#:

| Path | Contents |
|:--|:--|
| `fuzz/Evariops.Http.Fuzz` | the parsers: heads, chunks, HPACK, frames, WebSockets |
| `bench/Evariops.Http.Bench` | the load generator, and the comparison of a change with the code before it |
