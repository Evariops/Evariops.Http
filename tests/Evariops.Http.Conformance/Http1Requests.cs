using System.Buffers;
using System.Globalization;
using System.Text;

namespace Evariops.Http.Conformance;

/// <summary>Requests of HTTP/1.1 as RFC 9112 and RFC 9110 want them read. Each case says its section.</summary>
public sealed class Http1Requests
{
    private const string Host = "Host: a\r\n";

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/fields", static exchange =>
        {
            var text = new StringBuilder();
            for (int i = 0; i < exchange.Request.HeaderCount; i++)
            {
                exchange.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
                text.Append(CultureInfo.InvariantCulture, $"[{Encoding.Latin1.GetString(name)}={Encoding.Latin1.GetString(value)}]");
            }

            exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text.ToString()));
            return default;
        })
        .Map(Verb.Get, "/query", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, exchange.Request.Query);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(100_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Send("text/plain"u8, body);
        });

    /// <summary>The statuses of the responses, and whether the connection was left open for more.</summary>
    private static async Task<(int[] Statuses, bool IsOpen, string Answer)> AskAsync(string request)
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync(request);
        bool isOpen = !connection.Served.IsCompleted;
        string answer = isOpen ? Encoding.Latin1.GetString(connection.TakeAnswer()) : await connection.EndAsync();
        return ([.. answer.Split("HTTP/1.1 ").Skip(1).Select(static r => int.Parse(r.AsSpan(0, 3), CultureInfo.InvariantCulture))], isOpen, answer);
    }

    private static async Task StatusIsAsync(int status, string request)
    {
        (int[] statuses, _, _) = await AskAsync(request);
        Assert.Equal([status], statuses);
    }

    [Theory]
    // 2.2: an empty line before a request is ignored; a line ends with CR LF
    [InlineData("\r\nGET / HTTP/1.1\r\n" + Host + "\r\n")]
    [InlineData("\r\n\r\nGET / HTTP/1.1\r\n" + Host + "\r\n")]
    // 2.3 and RFC 9110, 2.5: a later minor version is served as the one that is known
    [InlineData("GET / HTTP/1.2\r\n" + Host + "\r\n")]
    [InlineData("GET / HTTP/1.9\r\n" + Host + "\r\n")]
    // 3.2: the four forms of a target
    [InlineData("GET http://a/ HTTP/1.1\r\n" + Host + "\r\n")]
    [InlineData("GET http://a HTTP/1.1\r\n" + Host + "\r\n")]
    [InlineData("GET HTTP://a/ HTTP/1.1\r\n" + Host + "\r\n")]
    [InlineData("OPTIONS * HTTP/1.1\r\n" + Host + "\r\n", 204)]
    [InlineData("GET /?a=b?c/d HTTP/1.1\r\n" + Host + "\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1]:8080\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost:\r\n\r\n")] // 3.2: empty, when the target has no authority
    [InlineData("GET / HTTP/1.1\r\nhOsT: a\r\n\r\n")]
    // 5: values
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X:\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: \t a \t \r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: \u00e9\r\n\r\n")] // RFC 9110, 5.5: obs-text
    [InlineData("GET / HTTP/1.1\r\n" + Host + "!#$%&'*+-.^_`|~: a\r\n\r\n")]
    // 6: bodies
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Content-Length: 0\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Content-Length: 3\r\n\r\nabc")] // one that nobody reads
    [InlineData("POST / HTTP/1.1\r\n" + Host + "\r\n")] // 6.3: no length is no body
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: Chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0003\r\nabc\r\n000\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\nA\r\n0123456789\r\na;x=\"y\"\r\n0123456789\r\n0\r\nX-Trailer: a\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n00000000000000000000000000000000003\r\nabc\r\n00000000000000000000\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a\r\nabc\r\n0;b=c;d\r\n\r\n")]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3 ;\ta = \"b;\\\"\u00e9 \\\\\" ; c\t=\td\r\nabc\r\n0\r\n\r\n")]
    public async Task A_right_request_is_served_and_the_connection_goes_on(string request, int status = 200)
    {
        (int[] statuses, bool isOpen, _) = await AskAsync(request + "GET / HTTP/1.1\r\n" + Host + "\r\n");
        Assert.Equal([status, 200], statuses);
        Assert.True(isOpen);
    }

    [Theory]
    // 2.2: a lone LF or CR ends nothing
    [InlineData("GET / HTTP/1.1\nHost: a\n\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\nX: b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nX: b\rc\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n Host: a\r\n\r\n", 400)] // a space before the first field
    // 3: the request line
    [InlineData("GET  / HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET /  HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET\t/ HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET / HTTP/1.1 \r\n" + Host + "\r\n", 400)]
    [InlineData("GET /\r\n" + Host + "\r\n", 400)]
    [InlineData("GET\r\n" + Host + "\r\n", 400)]
    [InlineData(" GET / HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("G(T / HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET / http/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET / HTTP/1.10\r\n" + Host + "\r\n", 400)]
    [InlineData("GET / HTTP/11\r\n" + Host + "\r\n", 400)]
    [InlineData("GET / HTTP/2.0\r\n" + Host + "\r\n", 505)]
    [InlineData("GET / HTTP/0.9\r\n" + Host + "\r\n", 505)]
    [InlineData("GET /a b HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET /\u00e9 HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET /\0 HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET /#a HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET a HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET * HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET http:///a HTTP/1.1\r\n" + Host + "\r\n", 400)]
    [InlineData("GET http://u@a/ HTTP/1.1\r\n" + Host + "\r\n", 400)] // RFC 9110, 4.2.4
    [InlineData("CONNECT a:80 HTTP/1.1\r\n" + Host + "\r\n", 501)]
    // 3.2: one host, and only one
    [InlineData("GET / HTTP/1.1\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a, b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a/b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: a:b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: u@a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1\r\n\r\n", 400)]
    // 5.1 and 5.2: a name holds no space, a value holds no line
    [InlineData("GET / HTTP/1.1\r\nHost : a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + ": a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X(: a\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: a\r\n b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: a\0b\r\n\r\n", 400)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: a\u007fb\r\n\r\n", 400)]
    // 6.1: what frames a body is told once, and understood
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n", 501)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 501)]
    // 6.3: where the last coding is another than chunked, nobody knows where the body ends
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: identity\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: xchunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked, gzip\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked, identity\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\nTransfer-Encoding: gzip\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip\r\nTransfer-Encoding: identity\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked, chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip, chunked, chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: , chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked,\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked;a=b\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: \"chunked\"\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: gzip, chunked\r\nContent-Length: 5\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding:\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding : chunked\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.0\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 400)]
    // 6.2: a length is digits
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: +3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: -3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 0x3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 3 3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 3, 3\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 3\r\nContent-Length: 4\r\n\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length:\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 99999999999999999999\r\n\r\n", 400)]
    // 7.1: chunks
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\r\nabc0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\r\nabcd\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n-3\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0x3\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n 3\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n;x\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\nFFFFFFFFFFFFFFFFF\r\nabc", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n10000000000000003\r\nabc\r\n0\r\n\r\n", 400)] // 3, if it did not hold all of it
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n00000000000000000000000000000000000000000000000000000000000000003\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a\nb\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\nX : a\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\nX\r\n\r\n", 400)]
    // 7.1.1: an extension has a name, and what it holds is whole
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3 \r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\t\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3 a\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3; \r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a;\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;;a\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;=a\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a= \r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=;b\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a b\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=b c\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;(\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=(\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\"b\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\"b\"c\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\"b\\\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a \r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\"\u007f\"\r\nabc\r\n0\r\n\r\n", 400)]
    // What other servers took for a request, or for the end of one, and proxies before them did not
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: a\r\r\r", 400)] // CVE-2026-28367: the end of a head
    [InlineData("GET / HTTP/1.1\r\n" + Host + "\rX", 400)] // CVE-2025-23167: the same
    [InlineData("GET / HTTP/1.1\r\n" + Host + "X: a\rTransfer-Encoding: chunked\r\n\r\n", 400)] // CVE-2023-30589: the end of a field
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 3\r\nContent-Length: 3\r\n\r\nabc", 400)] // CVE-2019-16792: the length twice, though it is the same
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: \u000bchunked\r\n\r\n0\r\n\r\n", 400)] // CVE-2019-16786: what is no space
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\u000c\r\n\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n:\r\n0123456789\r\n0\r\n\r\n", 400)] // CVE-2026-14180: what is no digit, and has the bits of some
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n\u00b3\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\ng\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\nffffffffffffffff\r\nabc", 400)] // CVE-2026-42580: -1, if it had a sign
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a\rb\r\nabc\r\n0\r\n\r\n", 400)] // CVE-2025-55315: a line that ends inside of an extension
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;a=\"\r\nabc\r\n0\r\n\r\nGET /\"\r\n\r\n", 400)] // CVE-2026-33870 and CVE-2026-2332: the same, where it is quoted
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\r\nabcXX0\r\n\r\n", 400)] // CVE-2024-53868: two bytes, whatever they are
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\r\nabc\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\n\r\n", 400)] // CVE-2025-22871: the last chunk
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\n\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\nX: a\n\r\n", 400)] // CVE-2023-45648: a trailer
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\nX: a\rb\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\n: a\r\n\r\n", 400)] // CVE-2023-25725: a field without a name
    // RFC 9110, 10.1.1
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Expect: 200-maybe\r\n\r\n", 417)]
    public async Task A_wrong_request_is_refused_and_ends_the_connection(string request, int status)
    {
        (int[] statuses, bool isOpen, string answer) = await AskAsync(request + "GET / HTTP/1.1\r\n" + Host + "\r\n");
        Assert.Equal([status], statuses); // what follows is not to be taken for a request
        Assert.False(isOpen);
        Assert.Contains("Connection: close\r\n", answer);
    }

    /// <summary>However the bytes of a request are cut, it is the same request.</summary>
    [Theory]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "\r\n", 200)]
    [InlineData("\r\nPOST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;x=y\r\nabc\r\n2\r\nde\r\n0\r\nX: a\r\n\r\n", 200)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3 ; x = \"y\\\";\" ;z\r\nabc\r\n0\r\n\r\n", 200)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3;x=\"y\"z\r\nabc\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Content-Length: 5\r\n\r\nabcde", 200)]
    [InlineData("GET / HTTP/1.1\r\nHost: a\nX: b\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n3\r\nabcd\r\n0\r\n\r\n", 400)]
    [InlineData("POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\nab: c\r\n: d\r\n\r\n", 400)]
    public async Task A_request_is_the_same_wherever_it_is_cut(string request, int status)
    {
        for (int cut = 1; cut < request.Length; cut++)
        {
            var connection = new EngineConnection(s_router);
            await connection.SendAsync(request[..cut]);
            if (!connection.Served.IsCompleted)
                await connection.SendAsync(request[cut..]);
            Assert.StartsWith($"HTTP/1.1 {status} ", await connection.EndAsync());
        }

        var slow = new EngineConnection(s_router);
        foreach (char one in request)
        {
            if (!slow.Served.IsCompleted)
                await slow.SendAsync(one.ToString());
        }

        Assert.StartsWith($"HTTP/1.1 {status} ", await slow.EndAsync());
    }

    [Fact]
    public async Task What_is_too_large_is_told_so()
    {
        await StatusIsAsync(414, "GET /" + new string('a', 9_000) + " HTTP/1.1\r\n" + Host + "\r\n");
        await StatusIsAsync(431, "GET / HTTP/1.1\r\n" + Host + "X: " + new string('a', 40_000) + "\r\n\r\n");
        await StatusIsAsync(431, "GET / HTTP/1.1\r\n" + Host + string.Concat(Enumerable.Repeat("X: a\r\n", 100)) + "\r\n");
        await StatusIsAsync(413, "POST / HTTP/1.1\r\n" + Host + "Content-Length: 100001\r\n\r\n");
    }

    /// <summary>RFC 9112, 3: too long a target is told so, and so is too long a method, whatever comes behind and however it comes.</summary>
    [Theory]
    [InlineData("GET /", 9_000, 414)]
    [InlineData("GET /", 40_000, 414)]
    [InlineData("GET http://a/", 40_000, 414)]
    [InlineData("A", 9_000, 501)]
    [InlineData("A", 40_000, 501)]
    public async Task What_is_too_long_in_the_first_line_is_told_so(string begins, int length, int status)
    {
        string request = begins + new string('a', length) + (begins == "A" ? " /" : "") + " HTTP/1.1\r\n" + Host + "\r\n";
        await StatusIsAsync(status, request);
        foreach (int piece in (int[])[1000, 8_000, 20_000, request.Length - 1])
        {
            var connection = new EngineConnection(s_router);
            for (int at = 0; at < request.Length && !connection.Served.IsCompleted; at += piece)
                await connection.SendAsync(request[at..Math.Min(request.Length, at + piece)]);
            Assert.StartsWith($"HTTP/1.1 {status} ", await connection.EndAsync());
        }

        var whole = new EngineConnection(s_router);
        await whole.SendWholeAsync(Encoding.Latin1.GetBytes(request));
        Assert.StartsWith($"HTTP/1.1 {status} ", await whole.EndAsync());
    }

    /// <summary>RFC 9112, 7.1.1: a server limits the extensions, for they are of no use and there is no end to them; those of all the chunks together.</summary>
    [Theory]
    [InlineData(1, 17_000)]
    [InlineData(1_000, 17)]
    public Task Extensions_without_end_are_refused(int chunks, int length) =>
        StatusIsAsync(400, "POST / HTTP/1.1\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n" + string.Concat(Enumerable.Repeat("1;" + new string('a', length - 1) + "\r\nb\r\n", chunks)) + "0\r\n\r\n");

    /// <summary>RFC 9112, 5.1: the space around a value is none of it.</summary>
    [Fact]
    public async Task A_handler_sees_the_fields_in_their_order_without_the_space_around_them() =>
        Assert.EndsWith("[Host=a][X=1][x=][X=a b]", (await AskAsync("GET /fields HTTP/1.1\r\n" + Host + "X:1\r\nx:  \r\nX: \ta b \r\n\r\n")).Answer);

    /// <summary>RFC 9112, 3.2.2: the target counts, and not the field.</summary>
    [Fact]
    public async Task An_absolute_target_is_that_of_its_path() =>
        Assert.EndsWith("\r\n\r\na=1", (await AskAsync("GET http://other/query?a=1 HTTP/1.1\r\n" + Host + "\r\n")).Answer);

    /// <summary>RFC 9112, 9.3.</summary>
    [Theory]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Connection: close\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Connection: a, CLOSE\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.1\r\n" + Host + "Connection: keep-alive\r\n\r\n", true)]
    [InlineData("GET / HTTP/1.0\r\n\r\n", false)]
    [InlineData("GET / HTTP/1.0\r\nConnection: Keep-Alive\r\n\r\n", true)]
    public async Task A_connection_lasts_as_long_as_its_client_says(string request, bool lasts)
    {
        (int[] statuses, bool isOpen, string answer) = await AskAsync(request);
        Assert.Equal([200], statuses);
        Assert.Equal(lasts, isOpen);
        Assert.Equal(!lasts, answer.Contains("Connection: close\r\n", StringComparison.Ordinal));
    }

    /// <summary>RFC 9110, 9.3.2.</summary>
    [Fact]
    public async Task HEAD_gets_the_head_of_GET()
    {
        string head = (await AskAsync("HEAD / HTTP/1.1\r\n" + Host + "\r\n")).Answer, get = (await AskAsync("GET / HTTP/1.1\r\n" + Host + "\r\n")).Answer;
        Assert.EndsWith("Content-Length: 4\r\n\r\n", head);
        Assert.Equal(WithoutDate(get), WithoutDate(head) + "root");

        static string WithoutDate(string answer) => string.Join("\r\n", answer.Split("\r\n").Where(static l => !l.StartsWith("Date: ", StringComparison.Ordinal)));
    }

    /// <summary>RFC 9110, 9.1: 405 is for the methods that a server knows, 501 for the others.</summary>
    [Theory]
    [InlineData("DELETE", 405)]
    [InlineData("get", 501)]
    [InlineData("BREW", 501)]
    public Task A_method_is_refused_for_what_it_is(string method, int status) => StatusIsAsync(status, $"{method} / HTTP/1.1\r\n{Host}\r\n");

    /// <summary>RFC 9110, 10.1.1: 100 is for a client that is about to be read, once, and that speaks HTTP/1.1.</summary>
    [Fact]
    public async Task A_client_that_waits_to_send_is_told_to_when_its_body_is_wanted()
    {
        const string Expect = "Expect: 100-continue\r\nContent-Length: 3\r\n\r\n";
        var connection = new EngineConnection(s_router);
        await connection.SendAsync("POST / HTTP/1.1\r\n" + Host + Expect);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", Encoding.Latin1.GetString(connection.TakeAnswer()));
        await connection.SendAsync("abc");
        Assert.EndsWith("\r\n\r\nabc", await connection.EndAsync());

        await StatusIsAsync(200, "POST / HTTP/1.1\r\n" + Host + Expect + "abc"); // it did not wait
        (int[] refused, bool isOpen, _) = await AskAsync("POST /none HTTP/1.1\r\n" + Host + Expect);
        Assert.Equal([404], refused);
        Assert.False(isOpen); // whether it still sends its body, nobody knows
        var old = new EngineConnection(s_router);
        await old.SendAsync("POST / HTTP/1.0\r\n" + Expect);
        Assert.Empty(old.TakeAnswer());
    }

    /// <summary>RFC 9110, 6.6.1 and 5.6.7.</summary>
    [Fact]
    public async Task A_response_is_dated()
    {
        string line = (await AskAsync("GET / HTTP/1.1\r\n" + Host + "\r\n")).Answer.Split("\r\n").Single(static l => l.StartsWith("Date: ", StringComparison.Ordinal));
        DateTime date = DateTime.ParseExact(line["Date: ".Length..], "ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        Assert.InRange(date, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow.AddSeconds(1));
    }
}
