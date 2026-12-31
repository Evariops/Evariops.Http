using System.Net;
using System.Net.WebSockets;
using System.Text;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Server;

public sealed class ServerOnRingsTests(RingsFixture server) : ServerTests(server), IClassFixture<RingsFixture>;

public sealed class ServerOnSocketsTests(SocketsFixture server) : ServerTests(server), IClassFixture<SocketsFixture>;

public sealed class ServerByAwsLcTests(AwsLcFixture server) : ServerTests(server), IClassFixture<AwsLcFixture>;

/// <summary>The whole server, asked by .NET's own clients over the loopback.</summary>
public abstract class ServerTests
{
    private readonly ServerFixture _server;

    protected ServerTests(ServerFixture server)
    {
        Assert.SkipUnless(server.Http1Port != 0, "io_uring is not available here, or AWS-LC was not made.");
        _server = server;
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public enum Endpoint
    {
        Http1,
        Http2,
        Http1OverTls,
        Http2OverTls,
        Http1OverStrictTls,
        Http2OverStrictTls,
    }

    /// <summary>Where a client goes, and how. As browsers do, .NET's own does its TLS where it can; by CNSA 2.0, that is done for it.</summary>
    private (string Scheme, int Port, Version Version, SocketsHttpHandler Handler) To(Endpoint endpoint)
    {
        Assert.SkipWhen(endpoint is Endpoint.Http1OverTls or Endpoint.Http2OverTls && !_server.Cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of this.");
        Version version = endpoint is Endpoint.Http1 or Endpoint.Http1OverTls or Endpoint.Http1OverStrictTls ? HttpVersion.Version11 : HttpVersion.Version20;
        var secure = new IPEndPoint(IPAddress.Loopback, _server.TlsPort);
        switch (endpoint)
        {
            case Endpoint.Http1:
                return ("http", _server.Http1Port, version, new SocketsHttpHandler());
            case Endpoint.Http2:
                return ("http", _server.Http2Port, version, new SocketsHttpHandler());
            case Endpoint.Http1OverTls or Endpoint.Http2OverTls:
                (string scheme, SocketsHttpHandler handler) = OpenSslStream.WebHandler(secure, _server.WebCertificateFile, version);
                return (scheme, _server.TlsPort, version, handler);
            default:
                return ("http", _server.TlsPort, version, OpenSslStream.Handler(secure, _server.CnsaCertificateFile, version.Major == 2 ? "h2" : "http/1.1"));
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Endpoint endpoint, string path, string? accepts = null)
    {
        (string scheme, int port, Version version, SocketsHttpHandler handler) = To(endpoint);
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://127.0.0.1:{port}{path}") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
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
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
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
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    public async Task Every_version_serves_a_file(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/files/page.html");
        Assert.Equal(ServerFixture.Page, await response.Content.ReadAsByteArrayAsync(Cancelled));
        using HttpResponseMessage outside = await GetAsync(endpoint, "/files/%2e%2e/secret");
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
    }

    /// <summary>One that is too large to be kept is read as it is sent.</summary>
    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    public async Task Every_version_serves_a_large_file(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/files/large");
        Assert.Equal(ServerFixture.Large.Length, response.Content.Headers.ContentLength);
        Assert.Equal(ServerFixture.Large, await response.Content.ReadAsByteArrayAsync(Cancelled));
    }

    /// <summary>40,000 bytes: more than a frame of HTTP/2.</summary>
    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http2OverTls)]
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    public async Task Every_version_gives_many_fields(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/fields");
        for (int i = 0; i < 50; i++)
            Assert.Equal(new string((char)('a' + i % 26), 800), Assert.Single(response.Headers.GetValues($"x-{i}")));
        Assert.Equal("hello", await response.Content.ReadAsStringAsync(Cancelled));
    }

    /// <summary>What is copied and what stays where it is leave together, whole or given up on the way, and each client has its own.</summary>
    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverTls)]
    [InlineData(Endpoint.Http2OverTls)]
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    public async Task Every_version_gives_many_bodies_at_once(Endpoint endpoint)
    {
        (string scheme, int port, Version version, SocketsHttpHandler handler) = To(endpoint);
        using var client = new HttpClient(handler);
        await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://127.0.0.1:{port}{(i % 3 == 0 ? "/large" : i % 3 == 1 ? "/static" : "/hello")}") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancelled);
            if (i % 3 == 2)
                return;
            await using Stream body = await response.Content.ReadAsStreamAsync(Cancelled);
            byte[] got = new byte[i < 12 ? ServerFixture.Large.Length : 100_000 + i]; // half of them have enough before the end
            await body.ReadExactlyAsync(got, Cancelled);
            Assert.True(ServerFixture.Large.AsSpan(0, got.Length).SequenceEqual(got));
        }));
    }

    /// <summary>Many frames of HTTP/2, and records of TLS.</summary>
    [Theory]
    [InlineData(Endpoint.Http1)]
    [InlineData(Endpoint.Http2)]
    [InlineData(Endpoint.Http1OverTls)]
    [InlineData(Endpoint.Http2OverTls)]
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    public async Task Every_version_gives_a_large_body(Endpoint endpoint)
    {
        using HttpResponseMessage response = await GetAsync(endpoint, "/large");
        byte[] body = await response.Content.ReadAsByteArrayAsync(Cancelled);
        Assert.True(ServerFixture.Large.AsSpan().SequenceEqual(body));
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
    [InlineData(Endpoint.Http1OverStrictTls)]
    [InlineData(Endpoint.Http2OverStrictTls)]
    [InlineData(Endpoint.Http1, 15)]
    [InlineData(Endpoint.Http2, 15)]
    [InlineData(Endpoint.Http1, 9)] // the client reads with no more than that
    [InlineData(Endpoint.Http2, 12)]
    public async Task A_WebSocket_gets_its_messages_back(Endpoint endpoint, int window = 0)
    {
        (string scheme, int port, Version version, SocketsHttpHandler handler) = To(endpoint);
        using var invoker = new HttpMessageInvoker(handler);
        using var client = new ClientWebSocket();
        client.Options.HttpVersion = version;
        client.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        if (window != 0)
            client.Options.DangerousDeflateOptions = new WebSocketDeflateOptions { ServerMaxWindowBits = window };
        await client.ConnectAsync(new Uri($"{scheme.Replace("http", "ws", StringComparison.Ordinal)}://127.0.0.1:{port}/ws"), invoker, Cancelled);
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
