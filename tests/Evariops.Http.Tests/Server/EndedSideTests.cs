using System.Net;
using System.Text;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Tests.Server;

/// <summary>A client over TLS that ends its side and reads nothing of what it asked for: what was being sent to it is over before the last word of the connection, and nobody else hears of it.</summary>
public sealed class EndedSideTests
{
    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(HttpTransport.Rings, "h2")]
    [InlineData(HttpTransport.Sockets, "h2")]
    [InlineData(HttpTransport.Rings, "http/1.1")]
    [InlineData(HttpTransport.Sockets, "http/1.1")]
    public async Task A_client_that_ends_its_side_and_reads_nothing_harms_nobody(HttpTransport transport, string protocol)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        byte[] large = new byte[20_000_000];
        using var identity = new TestIdentity();
        await using HttpServer server = HttpServer.CreateBuilder().Configure(o => o.Transport = transport).Listen("https://127.0.0.1:0").UseUsual([identity.ToCertificate()]).UseCryptography(UnderTest.Cryptography)
            .UseRouter(new Router().MapGet("/large", x => x.Response.SendStatic("a/b"u8, large)).MapGet("/fails", async x =>
            {
                await Task.Yield();
                x.Response.SendStatic("a/b"u8, large);
                throw new InvalidOperationException("It is being sent, and its handler has failed.");
            }).MapGet("/", static x => x.Response.Text("there"u8))).Build();
        server.Start();
        string[] ofHttp1 = ["GET /large HTTP/1.1\r\nHost: a\r\n\r\n", "GET /fails HTTP/1.1\r\nHost: a\r\n\r\n", "GET / HTTP/1.1\r\nHost: a\r\n\r\nGET /fails HTTP/1.1\r\nHost: a\r\n\r\n"];
        byte[] asks =
        [
            .. FrameClient.Preface[..24], .. FrameClient.Frame(FrameClient.Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF]), .. FrameClient.Frame(FrameClient.WindowUpdate, 0, 0, [0x7F, 0, 0, 0]),
            .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders | FrameClient.EndStream, 1, [0x82, 0x86, .. FrameClient.Literal(":path", "/large"), .. FrameClient.Literal(":authority", "a")]),
        ];
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            await using OpenSslStream client = await OpenSslStream.ConnectAsync(server.Addresses[0], identity.CertificateFile, protocol, Cancelled);
            await client.WriteAsync(protocol == "h2" ? asks : Encoding.ASCII.GetBytes(ofHttp1[i % ofHttp1.Length]), Cancelled);
            await Task.Delay(50 + 20 * i, Cancelled); // the server has sent what the kernel takes, and waits
            await client.EndWritingAsync(Cancelled);
            await Task.Delay(200, Cancelled);
        }));

        using var other = new HttpClient(OpenSslStream.Handler(server.Addresses[0], identity.CertificateFile, "h2")) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        Assert.Equal("there", await other.GetStringAsync("http://localhost/", Cancelled));
    }
}
