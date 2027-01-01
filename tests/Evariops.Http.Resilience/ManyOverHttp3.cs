using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tests.Tls;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Resilience;

/// <summary>
/// Many clients of HTTP/3 at once, with many requests each, whose handlers answer at once, or go on by other threads in the middle of what they read and write. What is done to a connection is never done by two threads, and
/// nobody waits for that: whatever one leaves for another is to be done, in its order, and by none twice.
/// </summary>
[Collection(nameof(Alone))]
public sealed class ManyOverHttp3
{
    private const int Clients = 16, Milliseconds = 1500, MostBody = 200_000;
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(20);

    private static readonly Router s_router = new Router()
        .MapPost("/now", static async x =>
        {
            await x.Request.ReadWholeAsync(MostBody);
            x.Response.Send("application/octet-stream"u8, x.Request.Body.ToArray());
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
        .MapPost("/holds", static async x =>
        {
            Thread.Sleep(5); // the ring has others serve what follows, for a time
            await x.Request.ReadWholeAsync(MostBody);
            x.Response.Send("application/octet-stream"u8, x.Request.Body.ToArray());
        });

    [Theory]
    [InlineData(HttpTransport.Rings, false)]
    [InlineData(HttpTransport.Rings, true)]
    [InlineData(HttpTransport.Sockets, false)]
    public async Task Each_has_its_response(HttpTransport transport, bool mayBlock)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        using var identity = new TestIdentity();
        await using HttpServer server = HttpServer.CreateBuilder().UseRouter(s_router).Configure(o => (o.Transport, o.HandlersMayBlock) = (transport, mayBlock)).ListenHttp3("https://127.0.0.1:0").UseUsual([identity.ToCertificate()])
            .UseCryptography(UnderTest.Cryptography).Build();
        server.Start();
        var wrong = new ConcurrentQueue<string>();
        int asked = 0;
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Clients).Select(seed => Task.Run(async () =>
        {
            var random = new Random(seed);
            while (GoesOn())
            {
                await using OpenSslQuic client = await OpenSslQuic.ConnectAsync(server.Addresses[0], identity.CertificateFile, "MLKEM1024");
                await (await client.OpenAsync(isBidirectional: false)).WriteAsync((byte[])[0, .. Frame(Settings)]);
                for (int round = random.Next(1, 40); round > 0 && GoesOn(); round--)
                    await Task.WhenAll(Enumerable.Range(0, random.Next(1, 12)).Select(_ => AskAsync(client, random.Next(40), random.Next(4) == 0 ? random.Next(MostBody) : random.Next(1, 3000), (byte)random.Next(255))).ToArray());
            }
        }, TestContext.Current.CancellationToken)));
        Assert.True(wrong.IsEmpty, string.Join('\n', wrong.Take(5)));
        Assert.InRange(asked, 100, int.MaxValue);

        bool GoesOn() => (clock.ElapsedMilliseconds < Milliseconds || (Volatile.Read(ref asked) < 100 && clock.ElapsedMilliseconds < 10 * Milliseconds)) && wrong.IsEmpty; // longer on a machine that is slow

        async Task AskAsync(OpenSslQuic client, int kind, int length, byte first)
        {
            string path = kind == 0 ? "/holds" : kind < 20 ? "/now" : "/later";
            byte[] body = new byte[length];
            for (int i = 0; i < length; i++)
                body[i] = (byte)(first + i * 13 + (i >> 9));
            try
            {
                using OpenSslQuic.Stream stream = await client.OpenAsync();
                Task<byte[]> answer = stream.ReadAllAsync();
                await Task.WhenAll(SendAsync(stream), answer).WaitAsync(s_patience, TestContext.Current.CancellationToken);
                List<(long Type, byte[] Payload)> frames = Read(await answer);
                if (StatusOf(frames[0].Payload) != 200 || !BodyOf(frames).AsSpan().SequenceEqual(body))
                    wrong.Enqueue($"{path}, {length} bytes: {StatusOf(frames[0].Payload)}, {BodyOf(frames).Length} bytes");
            }
            catch (Exception e)
            {
                wrong.Enqueue($"{path}, {length} bytes: {e.GetType().Name} {e.Message}");
            }

            Interlocked.Increment(ref asked);

            async Task SendAsync(OpenSslQuic.Stream stream)
            {
                const int Piece = 30_000;
                await stream.WriteAsync(Block(Request("POST", path)));
                for (int at = 0; at < length; at += Piece)
                    await stream.WriteAsync(Frame(Data, body[at..Math.Min(length, at + Piece)]));
                await stream.WriteAsync(Array.Empty<byte>(), ends: true);
            }
        }
    }
}
