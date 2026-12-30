using System.Net;
using System.Text;
using Evariops.Http.Hosting;
using Evariops.IO.Rings.Transport;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>A port in clear, where a client speaks HTTP/1.1 or HTTP/2: its first bytes tell, and nothing after them (RFC 9113, 3.3).</summary>
public sealed class BeginningTests
{
    private static readonly Router s_router = new Router().MapGet("/", static x => x.Text(x.Version.Major == 2 ? "2"u8 : "1.1"u8)).MapPost("/", static x => x.Text("posted"u8));

    private static byte[] First => Preface[..24];

    private static string TextOf(EngineConnection connection) => Encoding.ASCII.GetString(connection.TakeAnswer());

    private static string BodyOf(byte[] answer) => Encoding.ASCII.GetString([.. Read(answer).Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]);

    [Fact]
    public async Task A_client_that_begins_as_HTTP2_is_served_so()
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync([.. Preface, .. Get(1, "/")]);
        Assert.Equal("2", BodyOf(connection.TakeAnswer()));
        await connection.SendAsync(Get(3, "/"));
        Assert.Equal("2", BodyOf(connection.TakeAnswer()));
        Assert.False(connection.Served.IsCompleted);
        await connection.LeaveAsync();
        await connection.Served;
    }

    /// <summary>Cut anywhere, the server's own settings come first, and nothing before the client has said it all.</summary>
    [Fact]
    public async Task What_it_begins_with_may_come_in_two()
    {
        byte[] all = [.. Preface, .. Get(1, "/")];
        for (int cut = 1; cut < all.Length; cut++)
        {
            var connection = new EngineConnection(s_router);
            await connection.SendAsync(all[..cut]);
            byte[] early = connection.TakeAnswer();
            Assert.Equal(cut < 24, early.Length == 0);
            await connection.SendAsync(all[cut..]);
            Assert.Equal("2", BodyOf([.. early, .. connection.TakeAnswer()]));
        }
    }

    [Fact]
    public async Task It_may_come_byte_after_byte()
    {
        var connection = new EngineConnection(s_router);
        foreach (byte one in (byte[])[.. Preface, .. Get(1, "/")])
            await connection.SendAsync([one]);
        Assert.Equal("2", BodyOf(connection.TakeAnswer()));
    }

    /// <summary>What begins as it does and goes on otherwise is a request of HTTP/1.1, or none.</summary>
    [Theory]
    [InlineData("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 0\r\n\r\n", "HTTP/1.1 200")]
    [InlineData("PRI * HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 400")] // a proxy that passes the method on, and speaks for others
    [InlineData("PRI / HTTP/2.0\r\n\r\nSM\r\n\r\n", "HTTP/1.1 505")]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\rX", "HTTP/1.1 505")]
    [InlineData("PRI * HTTP/2.0\r\nHost: a\r\n\r\n", "HTTP/1.1 505")]
    [InlineData("PUT / HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 405")]
    public async Task Another_beginning_is_that_of_HTTP1(string start, string status)
    {
        foreach (int cut in (int[])[0, 1, 2, 3, 5, start.Length - 1])
        {
            var connection = new EngineConnection(s_router);
            await connection.SendAsync(start[..cut]);
            await connection.SendAsync(start[cut..]);
            Assert.StartsWith(status, TextOf(connection), StringComparison.Ordinal);
        }
    }

    /// <summary>Once it has spoken HTTP/1.1, a client goes on with it: whoever sends these bytes for another cannot turn the connection into something else.</summary>
    [Fact]
    public async Task Nobody_changes_on_the_way()
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.EndsWith("\r\n\r\n1.1", TextOf(connection), StringComparison.Ordinal);
        await connection.SendAsync([.. Preface, .. Get(1, "/")]);
        Assert.StartsWith("HTTP/1.1 505", TextOf(connection), StringComparison.Ordinal);
        Assert.True(connection.Served.IsCompleted);

        var together = new EngineConnection(s_router);
        await together.SendAsync([.. "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8, .. Preface, .. Get(1, "/")]);
        string answer = TextOf(together);
        Assert.StartsWith("HTTP/1.1 200", answer, StringComparison.Ordinal);
        Assert.Contains("HTTP/1.1 505", answer, StringComparison.Ordinal);
    }

    /// <summary>One that has begun and says no more has the time of a head.</summary>
    [Fact]
    public async Task The_rest_is_not_waited_for_for_ever()
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync(First[..20]);
        connection.Wait(30);
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>A server that stops tells either.</summary>
    [Fact]
    public async Task A_server_that_stops_ends_it()
    {
        var connection = new EngineConnection(s_router);
        await connection.SendAsync(Preface);
        connection.TakeAnswer();
        connection.Stop();
        connection.Wait(1);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == GoAway);
    }

    [Theory]
    [InlineData(HttpTransport.Rings)]
    [InlineData(HttpTransport.Sockets)]
    public async Task One_port_serves_both(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || RingTransport.IsAvailable(), "io_uring is not available here.");
        await using HttpServer server = new HttpServer(s_router, new HttpServerOptions { Transport = transport }).Listen(new IPEndPoint(IPAddress.Loopback, 0));
        server.Start();
        using var client = new HttpClient();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
        {
            Version version = i % 2 == 0 ? HttpVersion.Version11 : HttpVersion.Version20;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{server.Addresses[0]}/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal((version, i % 2 == 0 ? "1.1" : "2"), (response.Version, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
        }));
    }
}
