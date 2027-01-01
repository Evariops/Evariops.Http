using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Resilience;

/// <summary>The same over HTTP/2 (<see cref="ManyOverHttp3"/>), in clear and over TLS: each request has its own response, whole, whoever writes it and whoever is in the lane of its connection meanwhile.</summary>
[Collection(nameof(Alone))]
public sealed class ManyOverHttp2
{
    private const int Clients = 12, AtOnce = 24, Milliseconds = 700, MostBody = 200_000;
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);
    private static readonly byte[] s_much = [.. Enumerable.Range(0, 400_000).Select(static i => (byte)(i * 7 + (i >> 11)))];

    /// <summary>Each answers with what it is sent: at once, on another thread, piece by piece, from where it lies, and with something still to do behind it.</summary>
    internal static Router Echoes() => new Router()
        .MapGet("/much", static x => x.Response.Send("application/octet-stream"u8, s_much))
        .MapGet("/much/static", static x => x.Response.SendStatic("application/octet-stream"u8, s_much))
        .MapPost("/now", static async x =>
        {
            await x.Request.ReadWholeAsync(MostBody);
            x.Response.Send("application/octet-stream"u8, x.Request.Body.ToArray());
        })
        .MapPost("/elsewhere", static async x =>
        {
            await x.Request.ReadWholeAsync(MostBody);
            byte[] body = x.Request.Body.ToArray();
            await Task.Yield();
            x.Response.Send("application/octet-stream"u8, body);
        })
        .MapPost("/later", static async x =>
        {
            await Task.Yield();
            x.Response.Start("application/octet-stream"u8, -1);
            while (await x.Request.ReadAsync())
            {
                byte[] piece = x.Request.Body.ToArray();
                if (piece.Length % 3 == 0)
                    await Task.Yield();
                if (piece.Length % 7 == 0)
                    await Task.Delay(1);
                await x.Response.WriteAsync(new ReadOnlySequence<byte>(piece));
                if (piece.Length % 5 == 0)
                    await x.Response.FlushAsync();
            }
        })
        .MapPost("/static", static async x =>
        {
            await x.Request.ReadWholeAsync(MostBody);
            byte[] body = x.Request.Body.ToArray();
            await Task.Yield();
            x.Response.SendStatic("application/octet-stream"u8, body);
            await Task.Yield();
        })
        .MapPost("/holds", static async x =>
        {
            Thread.Sleep(5);
            await x.Request.ReadWholeAsync(MostBody);
            x.Response.Send("application/octet-stream"u8, x.Request.Body.ToArray());
        });

    [Theory]
    [InlineData(HttpTransport.Rings, false, false)]
    [InlineData(HttpTransport.Rings, false, true)]
    [InlineData(HttpTransport.Rings, true, true)]
    [InlineData(HttpTransport.Sockets, false, false)]
    [InlineData(HttpTransport.Sockets, false, true)]
    public async Task Each_has_its_response(HttpTransport transport, bool mayBlock, bool isTls)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        using var identity = new TestIdentity();
        HttpServerBuilder builder = HttpServer.CreateBuilder().UseRouter(Echoes()).Configure(o => (o.Transport, o.HandlersMayBlock) = (transport, mayBlock));
        if (isTls)
            builder.Listen("https://127.0.0.1:0").UseUsual([identity.ToCertificate()]).UseCryptography(UnderTest.Cryptography);
        else
            builder.ListenHttp2("http://127.0.0.1:0");
        await using HttpServer server = builder.Build();
        server.Start();
        var wrong = new ConcurrentQueue<string>();
        int asked = 0;
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Clients).Select(seed => Task.Run(async () =>
        {
            var random = new Random(seed);
            while (GoesOn())
            {
                using var client = new HttpClient(isTls ? OpenSslStream.Handler(server.Addresses[0], identity.CertificateFile, "h2") : new SocketsHttpHandler()) { Timeout = s_patience };
                await Task.WhenAll(Enumerable.Range(0, AtOnce).Select(_ => random.Next()).ToArray().Select(async of =>
                {
                    var own = new Random(of);
                    for (int i = own.Next(1, 60); i > 0 && GoesOn(); i--)
                        await (own.Next(6) == 0 ? GiveUpAsync(client, own.Next(2) == 0) : AskAsync(client, own.Next(60), own.Next(6) == 0 ? own.Next(MostBody) : own.Next(3000), (byte)own.Next(255)));
                }));
            }
        }, TestContext.Current.CancellationToken)));
        Assert.True(wrong.IsEmpty, string.Join('\n', wrong.Take(5)));
        Assert.InRange(asked, 100, int.MaxValue);

        // A large response whose client has enough before its end. Others wait meanwhile for it to take what it was sent, and are served as it does
        async Task GiveUpAsync(HttpClient client, bool isStatic)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Address(isStatic ? "/much/static" : "/much")) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
                await using Stream body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
                byte[] some = new byte[100_000];
                await body.ReadExactlyAsync(some, TestContext.Current.CancellationToken);
                if (!some.AsSpan().SequenceEqual(s_much.AsSpan(0, some.Length)))
                    wrong.Enqueue("/much: what came is not of it");
            }
            catch (Exception e)
            {
                wrong.Enqueue($"/much: {e.GetType().Name} {e.Message} {e.InnerException?.Message}");
            }
        }

        string Address(string path) => $"http://localhost:{((IPEndPoint)server.Addresses[0]).Port}{path}";

        bool GoesOn() => (clock.ElapsedMilliseconds < Milliseconds || (Volatile.Read(ref asked) < 100 && clock.ElapsedMilliseconds < 10 * Milliseconds)) && wrong.IsEmpty; // longer on a machine that is slow

        async Task AskAsync(HttpClient client, int kind, int length, byte first)
        {
            string path = kind switch { 0 => "/holds", < 15 => "/now", < 30 => "/elsewhere", < 40 => "/static", _ => "/later" };
            byte[] body = new byte[length];
            for (int i = 0; i < length; i++)
                body[i] = (byte)(first + i * 13 + (i >> 9));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Address(path)) { Content = new ByteArrayContent(body), Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
                byte[] answer = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
                if (response.StatusCode != HttpStatusCode.OK || !answer.AsSpan().SequenceEqual(body))
                    wrong.Enqueue($"{path}, {length} bytes: {(int)response.StatusCode}, {answer.Length} bytes");
            }
            catch (Exception e)
            {
                wrong.Enqueue($"{path}, {length} bytes: {e.GetType().Name} {e.Message} {e.InnerException?.Message}");
            }

            Interlocked.Increment(ref asked);
        }
    }
}
