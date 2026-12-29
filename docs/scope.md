# Scope

Evariops.Http is a production-grade HTTP server for .NET that stays small and very fast. Its speed is not to be traded: a change that makes the
server slower than it was is not taken.

## Rules

- **It stands alone.** `Evariops.Http` is one library, that references .NET itself, the rings of Evariops.IO and the codecs of its responses: no
  ASP.NET Core, no framework. A test holds it to that.
- **Everything is .NET.** The tests, conformance suites, load tools and scripts of this repository are C#. None of them needs a container, another
  language or another repository.
- **Only what an application or a host needs is public**, and each change to it is declared (`PublicAPI.Unshipped.txt`).
- **What is hot allocates nothing per request**, and works on UTF-8 bytes.

## What it covers

| Part | State |
|:--|:--|
| HTTP/1.1: strict parsing, chunks, pipelining, `100-continue`; HTTP/1.0 clients | there |
| HTTP/2, over TLS and in clear, flow control both ways, limits against floods | there |
| WebSockets over HTTP/1.1 | there |
| TLS 1.2 and 1.3 with ALPN, by the system's OpenSSL | there |
| Routing by path and method | there, minimal |
| Static files, with precompressed Brotli variants | there; no `ETag`, `Last-Modified`, `Range` nor conditional requests |
| Compression of responses, Brotli and gzip | there, for whole responses; not for those written piece by piece |
| Listening, accepting, limits of connections, stopping without cutting a request | there |
| Connections on io_uring, by Evariops.IO.Rings.Transport | there, and used wherever the system has it |
| Connections on .NET's sockets, where io_uring is refused, as in a container by default | there, taken without being asked |
| Trailers in both directions, and with them gRPC | to do: they are read, then dropped |
| WebSockets over HTTP/2 (RFC 8441) | to do |
| `permessage-deflate` (RFC 7692) | to do |
| HTTP/3 | to do: a third engine beside `Http1` and `Http2`. Its QUIC is to be chosen, System.Net.Quic and its native library or another |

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
- **HTTP/2 as applications expect it**: `:authority` is not given to handlers, and the pieces of a `cookie` are not joined.
- **Paths**: percent signs and dot segments are not normalized before routing.
- **WebSockets**: no subprotocol, no ping of the server's own: a peer that vanished without a word is never noticed.
- **Slow bodies over HTTP/2**: a client that sends nothing at all is cut after 60 seconds, one that sends a byte now and then is not, as it is over
  HTTP/1.1.
- **TLS**: one certificate for each endpoint, read once: no renewal without a restart, no choice by name (SNI), no client certificate.

## What a release waits for

- **Evariops.IO.Rings and Evariops.IO.Rings.Transport on nuget.org.** Until then they are built from a clone of Evariops.IO beside this repository, or
  from where `RingsSource` says (`Directory.Build.props`), and neither a package nor a CI of this repository alone is possible.

## Layout of the repository

| Path | Contents |
|:--|:--|
| `src/Evariops.Http` | the server, one folder for each namespace |
| `tests/Evariops.Http.Tests` | the engine alone, over connections in memory with a clock that the tests move; and the whole server over the loopback (`Server`), each test on io_uring and on .NET's sockets |
| `tests/Evariops.Http.Conformance` | RFC 9110, 9112, 9113, 7541 and 6455, case by case and section by section, over connections in memory |
| `tests/Evariops.Http.Resilience` | slow, broken and hostile clients by the thousand, what each can make the server hold, stopping among requests |
| `samples/WebServer` | the smallest server that shows each part |

Still to come, each of them in C#:

| Path | Contents |
|:--|:--|
| `fuzz/Evariops.Http.Fuzz` | the parsers: heads, chunks, HPACK, frames, WebSockets |
| `bench/Evariops.Http.Bench` | the load generator, and the comparison of a change with the code before it |
