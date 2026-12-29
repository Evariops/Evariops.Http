# Scope

Evariops.Http is a production-grade HTTP server for .NET that stays small and very fast. Its speed is not to be traded: a change that makes the
server slower than it was is not taken.

## Rules

- **The engine stands alone.** `Evariops.Http` references neither ASP.NET Core nor a transport; hosts are packages of their own. A test holds it
  to that.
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
| Host on Kestrel | there |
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

- **Observability**: no log, metric nor trace. A handler that throws gives a 500, and nobody knows why.
- **Settings**: every limit and delay is a constant.
- **The end of a request**: a handler is not told that its client has left.
- **HTTP/2 as applications expect it**: `:authority` is not given to handlers, and the pieces of a `cookie` are not joined.
- **Paths**: percent signs and dot segments are not normalized before routing.
- **WebSockets**: no subprotocol, no ping of the server's own, no close message when the server stops.
- **TLS**: one certificate for each endpoint, read once: no renewal without a restart, no choice by name (SNI), no client certificate.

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
| `src/Evariops.Http` | the engine, one folder for each namespace |
| `src/Evariops.Http.Kestrel` | the host on Kestrel |
| `tests/Evariops.Http.Tests` | the engine alone: connections in memory, and a clock that the tests move |
| `tests/Evariops.Http.Kestrel.Tests` | the whole server over the loopback, asked by .NET's own clients |
| `samples/WebServer` | the smallest server that shows each part |

Still to come, each of them in C#:

| Path | Contents |
|:--|:--|
| `tests/Evariops.Http.Conformance` | RFC 9110, 9112, 9113, 7541 and 6455, requirement by requirement, on the wire |
| `tests/Evariops.Http.Resilience` | slow, broken and hostile clients, floods, memory under load, stopping |
| `fuzz/Evariops.Http.Fuzz` | the parsers: heads, chunks, HPACK, frames, WebSockets |
| `bench/Evariops.Http.Bench` | the load generator, and the comparison of a change with the code before it |
