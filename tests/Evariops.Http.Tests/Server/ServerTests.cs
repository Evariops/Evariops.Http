using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace Evariops.Http.Tests.Server;

public sealed class ServerOnRingsTests(RingsFixture server) : ServerTests(server), IClassFixture<RingsFixture>;

public sealed class ServerOnSocketsTests(SocketsFixture server) : ServerTests(server), IClassFixture<SocketsFixture>;

/// <summary>The whole server, asked by .NET's own clients over the loopback.</summary>
public abstract class ServerTests
{
    private readonly ServerFixture _server;

    protected ServerTests(ServerFixture server)
    {
        Assert.SkipUnless(server.Http1Port != 0, "io_uring is not available here.");
        _server = server;
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public enum Endpoint
    {
        Http1,
        Http2,
        Http1OverTls,
        Http2OverTls,
    }

    private async Task<HttpResponseMessage> GetAsync(Endpoint endpoint, string path, string? accepts = null)
    {
        (string origin, Version version) = endpoint switch
        {
            Endpoint.Http1 => ($"http://127.0.0.1:{_server.Http1Port}", HttpVersion.Version11),
            Endpoint.Http2 => ($"http://127.0.0.1:{_server.Http2Port}", HttpVersion.Version20),
            Endpoint.Http1OverTls => ($"https://127.0.0.1:{_server.TlsPort}", HttpVersion.Version11),
            _ => ($"https://127.0.0.1:{_server.TlsPort}", HttpVersion.Version20),
        };
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made by the fixture, for this run
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, origin + path) { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        if (accepts is not null)
            request.Headers.Add("Accept-Encoding", accepts);
        HttpResponseMessage response = await client.SendAsync(request, Cancelled); // its body is read already
        Assert.Equal(version, response.Version);
        return response;
    }

    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverTls)]
    [InlineData(Endpoint.Http2OverTls)]
    public async Task Every_version_serves_a_request(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/hello");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
    }

    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverTls)]
    [InlineData(Endpoint.Http2OverTls)]
    public async Task Every_version_serves_a_file(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/files/page.html");
        Assert.Equal(ServerFixture.Page, await response.Content.ReadAsByteArrayAsync(Cancelled));
        using HttpResponseMessage outside = await GetAsync(endpoint, "/files/%2e%2e/server.key");
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
    }

    /// <summary>40,000 bytes: more than a frame of HTTP/2.</summary>
    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http2OverTls)]
    public async Task Every_version_gives_many_fields(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/fields");
        for (int i = 0; i < 50; i++)
            Assert.Equal(new string((char)('a' + i % 26), 800), Assert.Single(response.Headers.GetValues($"x-{i}")));
        Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
    }

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    [InlineData(null)]
    public async Task A_response_is_compressed_for_who_accepts_it(string? coding)
    {
        using HttpResponseMessage response = await GetAsync(Endpoint.Http1, "/compressed", coding);
        Assert.Equal(coding is null ? [] : [coding], response.Content.Headers.ContentEncoding);
        await using Stream body = await response.Content.ReadAsStreamAsync(Cancelled);
        await using Stream text = coding switch
        {
            "br" => new System.IO.Compression.BrotliStream(body, System.IO.Compression.CompressionMode.Decompress),
            "gzip" => new System.IO.Compression.GZipStream(body, System.IO.Compression.CompressionMode.Decompress),
            _ => body,
        };
        var whole = new MemoryStream();
        await text.CopyToAsync(whole, Cancelled);
        Assert.Equal(ServerFixture.Page, whole.ToArray());
    }

    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverTls)]
    [InlineData(Endpoint.Http2OverTls)]
    [InlineData(Endpoint.Http1, 15)]
    [InlineData(Endpoint.Http2, 15)]
    [InlineData(Endpoint.Http1, 9)] // the client reads with no more than that
    [InlineData(Endpoint.Http2, 12)]
    public async Task A_WebSocket_gets_its_messages_back(Endpoint endpoint, int window = 0)
    {
        (string origin, Version version) = endpoint switch
        {
            Endpoint.Http1 => ($"ws://127.0.0.1:{_server.Http1Port}", HttpVersion.Version11),
            Endpoint.Http2 => ($"ws://127.0.0.1:{_server.Http2Port}", HttpVersion.Version20),
            Endpoint.Http1OverTls => ($"wss://127.0.0.1:{_server.TlsPort}", HttpVersion.Version11),
            _ => ($"wss://127.0.0.1:{_server.TlsPort}", HttpVersion.Version20),
        };
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made by the fixture, for this run
        using var invoker = new HttpMessageInvoker(handler);
        using var client = new ClientWebSocket();
        client.Options.HttpVersion = version;
        client.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        if (window != 0)
            client.Options.DangerousDeflateOptions = new WebSocketDeflateOptions { ServerMaxWindowBits = window };
        await client.ConnectAsync(new Uri(origin + "/ws"), invoker, Cancelled);
        var buffer = new byte[200_000];
        foreach (int length in new[] { 3, 0, 5_000, 200_000 })
        {
            string text = string.Create(length, 0, static (span, _) =>
            {
                var random = new Random(1);
                for (int i = 0; i < span.Length; i++)
                    span[i] = i > 700 && random.Next(4) != 0 ? span[i - 1 - random.Next(700)] : (char)('a' + random.Next(26));
            });
            await client.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, Cancelled);
            int had = 0;
            WebSocketReceiveResult got;
            do
            {
                got = await client.ReceiveAsync(new ArraySegment<byte>(buffer, had, buffer.Length - had), Cancelled);
                had += got.Count;
            }
            while (!got.EndOfMessage);
            Assert.Equal((WebSocketMessageType.Text, text), (got.MessageType, Encoding.UTF8.GetString(buffer, 0, had)));
        }

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Cancelled);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, client.CloseStatus);
    }
}
