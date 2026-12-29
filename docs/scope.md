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
- **WebSockets**: no subprotocol, no ping of the server's own, no close message when the server stops.
- **TLS**: one certificate for each endpoint, read once: no renewal without a restart, no choice by name (SNI), no client certificate.

## What a release waits for

- **Evariops.IO.Rings and Evariops.IO.Rings.Transport on nuget.org.** Until then they are built from a clone of Evariops.IO beside this repository, or
  from where `RingsSource` says (`Directory.Build.props`), and neither a package nor a CI of this repository alone is possible.

## To confirm with a test, then to fix

Found by reading the code. None has been reproduced yet.

| Where | What |
|:--|:--|
| HTTP/1.1, the delay of a body | It is forgotten as soon as the handler waits for the first time: a client that never sends its body would be kept. From the second read on it stays set while the handler works: one that takes more than 5 seconds would be cut |
| HTTP/2, the delay of an idle connection | It is chosen when a read begins: after a response that waited, the connection would have none, and would not see that the server stops |
| HTTP/1.1, a body with invalid chunks that its handler did not read | The client would get two responses to one request |
| Fields of the response | Their values are not checked: a CR LF from an application would split the response |
| Statuses 204 and 304 | A body, or `Transfer-Encoding`, is not refused |
| 405 | It has no `Allow`, which RFC 9110 requires |
| HTTP/2, a response head of more than 16 KiB | It would leave as one frame, larger than the client allows |
| HTTP/1.1, reason phrases | Most statuses (201, 301, 302, 401, 403, 429, 503...) say `Unknown` |

## Layout of the repository

| Path | Contents |
|:--|:--|
| `src/Evariops.Http` | the server, one folder for each namespace |
| `tests/Evariops.Http.Tests` | the engine alone, over connections in memory with a clock that the tests move; and the whole server over the loopback (`Server`), each test on io_uring and on .NET's sockets |
| `samples/WebServer` | the smallest server that shows each part |

Still to come, each of them in C#:

| Path | Contents |
|:--|:--|
| `tests/Evariops.Http.Conformance` | RFC 9110, 9112, 9113, 7541 and 6455, requirement by requirement, on the wire |
| `tests/Evariops.Http.Resilience` | slow, broken and hostile clients, floods, memory under load, stopping |
| `fuzz/Evariops.Http.Fuzz` | the parsers: heads, chunks, HPACK, frames, WebSockets |
| `bench/Evariops.Http.Bench` | the load generator, and the comparison of a change with the code before it |
