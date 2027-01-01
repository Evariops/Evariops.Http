using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Evariops.Http.Tests.Http3;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.WebSockets;

/// <summary>What a handler says of a WebSocket as it accepts it: the same is done of it, whatever the version of HTTP.</summary>
public sealed class AcceptContextTests
{
    private static readonly byte[] s_ping = [0x89, 0], s_pong = [0x8A, 0x80, 0, 0, 0, 0];

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>A WebSocket that says how long each message is, over any version.</summary>
    private sealed class Client(int version, EngineConnection? connection, QuicInMemory? quic, QuicInMemoryStream? stream)
    {
        public static async Task<Client> OpenAsync(int version, WebSocketAcceptContext context, bool isCompressed = false)
        {
            Router router = new Router().MapGet("/ws", async exchange =>
            {
                using WebSocketLink socket = exchange.AcceptWebSocket(context);
                do
                {
                    while (socket.TryRead(out _, out ReadOnlySpan<byte> message))
                        socket.Write(MessageKind.Text, Encoding.ASCII.GetBytes($"{message.Length}"));
                }
                while (await socket.WaitAsync());
            });
            const string Extension = "permessage-deflate";
            if (version == 3)
            {
                var quic = new QuicInMemory(router);
                QuicInMemoryStream stream = quic.Open();
                await stream.SendAsync(Http3Client.Block([Http3Client.Literal(":method", "CONNECT"), Http3Client.Literal(":protocol", "websocket"), Http3Client.Literal(":scheme", "https"), Http3Client.Literal(":authority", "a"),
                    Http3Client.Literal(":path", "/ws"), .. isCompressed ? [Http3Client.Literal("sec-websocket-extensions", Extension)] : (byte[][])[]]));
                await stream.TakeAsync();
                return new Client(version, null, quic, stream);
            }

            var connection = new EngineConnection(router, isHttp2: version == 2);
            await connection.SendAsync(version == 2
                ? [.. Preface, .. Frame(Headers, EndHeaders, 1, [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws"), .. Literal(":authority", "a"), .. isCompressed ? Literal("sec-websocket-extensions", Extension) : []])]
                : Encoding.ASCII.GetBytes($"GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n{(isCompressed ? $"Sec-WebSocket-Extensions: {Extension}\r\n" : "")}\r\n"));
            connection.TakeAnswer();
            return new Client(version, connection, null, null);
        }

        public async Task SayAsync(byte[] bytes)
        {
            if (stream is not null)
                await stream.SendAsync(Http3Client.Frame(Http3Client.Data, bytes));
            else if (version == 1)
                await connection!.SendAsync(bytes);
            else
                await connection!.SendAsync([.. bytes.Chunk(16_000).SelectMany(static p => Frame(Data, 0, 1, p))]);
        }

        /// <summary>What it has been sent.</summary>
        public async Task<byte[]> HearAsync()
        {
            if (stream is not null)
                return Http3Client.BodyOf(Http3Client.Read(await stream.TakeAsync()));
            byte[] bytes = connection!.TakeAnswer();
            return version == 1 ? bytes : [.. Read(bytes).Where(static f => f is { Type: Data, Stream: 1 }).SelectMany(static f => f.Payload)];
        }

        public async Task WaitAsync(int seconds)
        {
            if (stream is not null)
                await stream.TakenAsync();
            connection?.Wait(seconds);
            quic?.Wait(seconds);
        }

        /// <summary>Whether the server has given it up, the last bytes that it was sent aside.</summary>
        public async Task<bool> IsCutAsync()
        {
            if (version == 1)
                return connection!.Aborted is not null;
            if (version == 2)
                return Read(connection!.TakeAnswer()).Any(static f => f.Type == RstStream);
            await Task.Delay(50, Cancelled);
            return stream!.IsReadRefused;
        }
    }

    /// <summary>A frame of a client, which is masked, by nothing.</summary>
    private static byte[] Message(byte[] payload, bool isCompressed = false)
    {
        var length = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, payload.Length);
        return [(byte)(isCompressed ? 0xC2 : 0x82), .. payload.Length < 126 ? [(byte)(0x80 | payload.Length)] : payload.Length < 65536 ? [0xFE, .. length[6..]] : (byte[])[0xFF, .. length], 0, 0, 0, 0, .. payload];
    }

    private static byte[] Deflated(byte[] text)
    {
        using var into = new MemoryStream();
        using (var deflate = new DeflateStream(into, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(text);
            deflate.Flush();
            return into.ToArray()[..^4];
        }
    }

    // ---- How large a message may be ---------------------------------------------------------------------------

    public static readonly MatrixTheoryData<int, bool> Messages = new([1, 2, 3], [false, true]);

    [Theory]
    [MemberData(nameof(Messages))]
    public async Task A_message_may_be_as_large_as_is_told(int version, bool isCompressed)
    {
        Client client = await Client.OpenAsync(version, new() { MaxMessageSize = 200_000, DangerousEnableCompression = isCompressed }, isCompressed);
        await client.SayAsync(Of(200_000));
        Assert.EndsWith("200000", Encoding.Latin1.GetString(await client.HearAsync()));
        await client.SayAsync(Of(200_001));
        Assert.Equal([0x88, 2, 0x03, 0xF1], await client.HearAsync()); // 1009

        client = await Client.OpenAsync(version, new() { MaxMessageSize = 100, DangerousEnableCompression = isCompressed }, isCompressed);
        await client.SayAsync(Of(100));
        Assert.EndsWith("100", Encoding.Latin1.GetString(await client.HearAsync()));
        await client.SayAsync(Of(101));
        Assert.Equal([0x88, 2, 0x03, 0xF1], await client.HearAsync());

        client = await Client.OpenAsync(version, new() { MaxMessageSize = 3_000_000, DangerousEnableCompression = isCompressed }, isCompressed);
        await client.SayAsync(Of(2_500_000)); // more than by default
        Assert.EndsWith("2500000", Encoding.Latin1.GetString(await client.HearAsync()));

        byte[] Of(int length) => isCompressed ? Message(Deflated(new byte[length]), isCompressed: true) : Message(new byte[length]);
    }

    // ---- How long a client may be silent ----------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task It_is_asked_when_and_for_as_long_as_is_told(int version)
    {
        Client client = await Client.OpenAsync(version, new() { KeepAliveInterval = TimeSpan.FromSeconds(100), KeepAliveTimeout = TimeSpan.FromSeconds(7) });
        for (int i = 0; i < 3; i++)
        {
            await client.WaitAsync(99);
            Assert.False(await client.IsCutAsync());
            await client.WaitAsync(1);
            Assert.Equal(s_ping, await client.HearAsync());
            await client.WaitAsync(6);
            Assert.False(await client.IsCutAsync());
            await client.SayAsync(s_pong);
        }

        await client.WaitAsync(100);
        Assert.Equal(s_ping, await client.HearAsync());
        await client.WaitAsync(7);
        Assert.True(await client.IsCutAsync());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task Or_never(int version, bool isAsked)
    {
        Client client = await Client.OpenAsync(version, isAsked ? new() { KeepAliveTimeout = Timeout.InfiniteTimeSpan } : new() { KeepAliveInterval = TimeSpan.Zero });
        if (isAsked)
        {
            await client.WaitAsync(30);
            Assert.Equal(s_ping, await client.HearAsync()); // once
        }

        await client.WaitAsync(100_000);
        Assert.False(await client.IsCutAsync());
        await client.SayAsync(Message([1, 2, 3]));
        Assert.Equal([0x81, 1, (byte)'3'], await client.HearAsync());
    }

    [Fact]
    public void What_makes_no_sense_is_refused()
    {
        Assert.All((int[])[0, -1, (1 << 30) + 1], static s => Assert.Throws<ArgumentOutOfRangeException>(() => new WebSocketAcceptContext { MaxMessageSize = s }));
        Assert.Throws<ArgumentOutOfRangeException>(static () => new WebSocketAcceptContext { KeepAliveInterval = TimeSpan.FromSeconds(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(static () => new WebSocketAcceptContext { KeepAliveTimeout = TimeSpan.FromSeconds(-1) });
    }
}
