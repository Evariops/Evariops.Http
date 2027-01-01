using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Http.Tests.Tls;

namespace Evariops.Http.Resilience;

/// <summary>
/// The same over HTTP/1.1 (<see cref="ManyOverHttp2"/>), where requests come together on each connection, and what was answered to the first leaves while the handlers of the next go on elsewhere: each has its own response, whole,
/// in the order that they were asked in.
/// </summary>
[Collection(nameof(Alone))]
public sealed class ManyOverHttp1
{
    private const int Clients = 24, MostTogether = 12, Milliseconds = 700, MostBody = 200_000;

    private static readonly string[] s_paths = ["/holds", "/now", "/now", "/now", "/now", "/now", "/now", "/elsewhere", "/elsewhere", "/elsewhere", "/elsewhere", "/static", "/static", "/later", "/later", "/later"];

    [Theory]
    [InlineData(HttpTransport.Rings, false, false)]
    [InlineData(HttpTransport.Rings, false, true)]
    [InlineData(HttpTransport.Rings, true, true)]
    [InlineData(HttpTransport.Sockets, false, false)]
    [InlineData(HttpTransport.Sockets, false, true)]
    public async Task Each_has_its_response(HttpTransport transport, bool mayBlock, bool isTls)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        using var late = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        late.CancelAfter(TimeSpan.FromSeconds(30));
        using var identity = new TestIdentity();
        HttpServerBuilder builder = HttpServer.CreateBuilder().UseRouter(ManyOverHttp2.Echoes()).Configure(o => (o.Transport, o.HandlersMayBlock) = (transport, mayBlock));
        if (isTls)
            builder.Listen("https://127.0.0.1:0").UseUsual([identity.ToCertificate()]).UseCryptography(UnderTest.Cryptography);
        else
            builder.Listen("http://127.0.0.1:0");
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
                await using Stream stream = await ConnectAsync();
                using var input = new BufferedStream(new ReadsOnly(stream), 64 * 1024);
                for (int i = random.Next(1, 40); i > 0 && GoesOn(); i--)
                    await AskAsync(stream, input, random);
            }
        }, late.Token)));
        Assert.True(wrong.IsEmpty, string.Join('\n', wrong.Take(5)));
        Assert.InRange(asked, 100, int.MaxValue);

        bool GoesOn() => (clock.ElapsedMilliseconds < Milliseconds || (Volatile.Read(ref asked) < 100 && clock.ElapsedMilliseconds < 10 * Milliseconds)) && wrong.IsEmpty; // longer on a machine that is slow

        async Task<Stream> ConnectAsync()
        {
            if (isTls)
                return await OpenSslStream.ConnectAsync(server.Addresses[0], identity.CertificateFile, "http/1.1", late.Token);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(server.Addresses[0], late.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }

        async Task AskAsync(Stream stream, Stream input, Random random)
        {
            (string Path, byte[] Body)[] requests = [.. Enumerable.Range(0, random.Next(1, MostTogether + 1)).Select(_ => (s_paths[random.Next(s_paths.Length)], Body(random)))];
            using var all = new MemoryStream();
            foreach ((string path, byte[] body) in requests)
            {
                all.Write(Encoding.ASCII.GetBytes($"POST {path} HTTP/1.1\r\nHost: localhost\r\nContent-Length: {body.Length}\r\n\r\n"));
                all.Write(body);
            }

            Task sent = stream.WriteAsync(all.ToArray(), late.Token).AsTask();
            if (random.Next(8) == 0)
                await Task.Delay(random.Next(10), late.Token); // it does not read at once what it is sent
            try
            {
                foreach ((string path, byte[] body) in requests)
                {
                    (string head, byte[] answer) = await TakeAsync(input);
                    if (!head.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) || !answer.AsSpan().SequenceEqual(body))
                        wrong.Enqueue($"{path}, {body.Length} bytes: {answer.Length} bytes behind {head}");
                    Interlocked.Increment(ref asked);
                }

                await sent;
            }
            catch (Exception e)
            {
                wrong.Enqueue($"{string.Join(", ", requests.Select(static r => $"{r.Path} {r.Body.Length}"))}: {e.GetType().Name} {e.Message}");
            }
        }

        async Task<(string Head, byte[] Body)> TakeAsync(Stream input)
        {
            var head = new StringBuilder();
            string? length = null;
            while (await LineAsync(input) is { Length: > 0 } line)
            {
                head.Append(line).Append(" / ");
                if (line.StartsWith("Content-Length: ", StringComparison.Ordinal))
                    length = line["Content-Length: ".Length..];
            }

            if (length is not null)
                return (head.ToString(), await BytesAsync(input, int.Parse(length, CultureInfo.InvariantCulture)));
            var body = new MemoryStream();
            while (int.Parse(await LineAsync(input), NumberStyles.HexNumber, CultureInfo.InvariantCulture) is > 0 and var size)
            {
                body.Write(await BytesAsync(input, size));
                Assert.Equal("", await LineAsync(input));
            }

            Assert.Equal("", await LineAsync(input));
            return (head.ToString(), body.ToArray());
        }

        async Task<byte[]> BytesAsync(Stream input, int count)
        {
            byte[] bytes = new byte[count];
            await input.ReadExactlyAsync(bytes, late.Token);
            return bytes;
        }

        async Task<string> LineAsync(Stream input)
        {
            var line = new StringBuilder();
            byte[] one = new byte[1];
            while (true)
            {
                await input.ReadExactlyAsync(one, late.Token);
                if (one[0] == '\n')
                    return line.ToString(0, line.Length - 1);
                line.Append((char)one[0]);
            }
        }
    }

    private static byte[] Body(Random random)
    {
        byte[] body = new byte[random.Next(10) == 0 ? random.Next(MostBody) : random.Next(2000)];
        random.NextBytes(body);
        return body;
    }

    /// <summary>For what is read ahead, which is not written to: another goes on writing there meanwhile.</summary>
    private sealed class ReadsOnly(Stream stream) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => stream.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => stream.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
