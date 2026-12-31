using System.Buffers;
using Evariops.Http.Files;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Resilience;

/// <summary>What a client can make the server hold: a bound for each, whatever it asks for and however it does it. The tests of this class run alone.</summary>
[Collection(nameof(Alone))]
public sealed class HeldMemory
{
    private const int Megabyte = 1024 * 1024;

    /// <summary>What is allocated and still held of what <paramref name="act"/> did.</summary>
    private static async Task<long> HeldByAsync(Func<Task<object>> act)
    {
        long before = GC.GetTotalMemory(forceFullCollection: true);
        object kept = await act();
        long after = GC.GetTotalMemory(forceFullCollection: true);
        GC.KeepAlive(kept);
        return after - before;
    }

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.Send("application/octet-stream"u8, new byte[Megabyte]);
            return default;
        })
        .Map(Verb.Get, "/pieces", static async exchange =>
        {
            exchange.Response.Start("application/octet-stream"u8, -1);
            var piece = new ReadOnlySequence<byte>(new byte[16 * 1024]);
            for (int i = 0; i < 1000; i++)
                await exchange.Response.WriteAsync(piece);
        })
        .Map(Verb.Post, "/unread", static _ => new ValueTask(new TaskCompletionSource().Task))
        .Map(Verb.Get, "/ws", static async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket();
            do
            {
                while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                    socket.Write(kind, message);
            }
            while (await socket.WaitAsync());
        });

    /// <summary>256 responses of 1 MiB to a client that takes none of them: its window is closed.</summary>
    [Fact]
    public async Task Responses_that_an_HTTP2_client_does_not_take()
    {
        long held = await HeldByAsync(static async () =>
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0])]);
            for (int i = 0; i < 256; i++)
                await connection.SendAsync(Get(2 * i + 1, "/large"));
            connection.TakeAnswer();
            Assert.False(connection.Served.IsCompleted);
            return connection;
        });
        Assert.True(held < 8 * Megabyte, $"{held:N0} bytes");
    }

    /// <summary>The same with a file of 4 MiB, that is too large to be kept: as many times as it is asked for, it would be a gigabyte.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_that_a_client_does_not_take(bool isHttp2)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "large"), new byte[4 * Megabyte], TestContext.Current.CancellationToken);
            Router router = new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(directory.FullName));
            long held = await HeldByAsync(async () =>
            {
                var all = new List<EngineConnection>();
                for (int i = 0; i < (isHttp2 ? 1 : 32); i++)
                {
                    var connection = new EngineConnection(router, isHttp2);
                    all.Add(connection);
                    await connection.SendAsync(isHttp2 ? [.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0]), .. Enumerable.Range(0, 256).SelectMany(static n => Get(2 * n + 1, "/files/large"))]
                        : "GET /files/large HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray());
                }

                await Task.Delay(300, TestContext.Current.CancellationToken); // files are read elsewhere, as far as they are to be
                foreach (EngineConnection connection in all)
                {
                    int length = connection.TakeAnswer().Length;
                    for (int i = 0; i < 2000 && length < 64; i++)
                    {
                        await Task.Delay(5, TestContext.Current.CancellationToken);
                        length += connection.TakeAnswer().Length;
                    }

                    Assert.InRange(length, 64, 8 * Megabyte);
                }

                return all;
            });
            Assert.True(held < 16 * Megabyte, $"{held:N0} bytes");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Those that it did not take at once come once it does, every one of them.</summary>
    [Fact]
    public async Task Responses_that_waited_for_their_client_all_come()
    {
        const int Streams = 100;
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0])]);
        for (int i = 0; i < Streams; i++)
            await connection.SendAsync(Get(2 * i + 1, "/large"));
        await connection.SendAsync(Frame(RstStream, 0, 2 * 50 + 1, [0, 0, 0, 8])); // but one, that it gave up meanwhile
        var got = new Dictionary<int, long>();
        var ended = new HashSet<int>();
        var rest = new List<byte>();
        Take();
        await connection.SendAsync(Frame(Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF])); // the windows of the streams, those to come too
        for (int i = 0; i < 400 && ended.Count < Streams - 1; i++)
        {
            await connection.SendAsync(Frame(WindowUpdate, 0, 0, [0, 0x10, 0, 0]));
            Take();
        }

        Assert.Equal(Streams - 1, ended.Count);
        Assert.All(ended, stream => Assert.Equal(Megabyte, got[stream]));

        void Take()
        {
            while (connection.TakeAnswer() is { Length: > 0 } answer) // each time some is taken, more comes
                rest.AddRange(answer);
            foreach ((byte type, byte flags, int stream, byte[] payload) in ReadWhole(rest))
            {
                if (type != Data)
                    continue;
                got[stream] = got.GetValueOrDefault(stream) + payload.Length;
                if ((flags & EndStream) != 0)
                    ended.Add(stream);
            }
        }
    }

    /// <summary>The frames that are there whole; the beginning of another stays for the next time.</summary>
    private static List<(byte Type, byte Flags, int Stream, byte[] Payload)> ReadWhole(List<byte> bytes)
    {
        int end = 0;
        while (end + 9 <= bytes.Count && end + 9 + ((bytes[end] << 16) | (bytes[end + 1] << 8) | bytes[end + 2]) is var next && next <= bytes.Count)
            end = next;
        List<(byte, byte, int, byte[])> frames = Read([.. bytes.GetRange(0, end)]);
        bytes.RemoveRange(0, end);
        return frames;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_in_pieces_that_its_client_does_not_take(bool isHttp2)
    {
        long held = await HeldByAsync(async () =>
        {
            var connection = new EngineConnection(s_router, isHttp2);
            await connection.SendAsync(isHttp2 ? [.. Preface, .. Get(1, "/pieces")] : "GET /pieces HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray());
            return connection;
        });
        Assert.True(held < Megabyte, $"{held:N0} bytes");
    }

    /// <summary>A hundred bodies at once that no handler reads: the window of the connection bounds them together.</summary>
    [Fact]
    public async Task Bodies_that_no_handler_reads()
    {
        long held = await HeldByAsync(static async () =>
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync(Preface);
            byte[] piece = new byte[16_384];
            for (int i = 0; i < 100 && !connection.Served.IsCompleted; i++)
            {
                await connection.SendAsync(Frame(Headers, EndHeaders, 2 * i + 1, [0x83, 0x86, .. Literal(":path", "/unread")]));
                await connection.SendAsync(Frame(Data, 0, 2 * i + 1, piece));
            }

            return connection;
        });
        Assert.True(held < 4 * Megabyte, $"{held:N0} bytes");
    }

    /// <summary>A thousand requests in one go from a client that reads nothing.</summary>
    [Fact]
    public async Task Requests_that_come_together_from_a_client_that_reads_nothing()
    {
        long held = await HeldByAsync(static async () =>
        {
            var connection = new EngineConnection(s_router);
            await connection.SendAsync(string.Concat(Enumerable.Repeat("GET /large HTTP/1.1\r\nHost: a\r\n\r\n", 1000)));
            return connection;
        });
        Assert.True(held < 3 * Megabyte, $"{held:N0} bytes");
    }

    /// <summary>Most of the connections of a server wait: what each holds decides how many there may be.</summary>
    [Theory]
    [InlineData("GET /none HTTP/1.1\r\nHost: a\r\n\r\n", 5_000)]
    [InlineData("GET /ws HTTP/1.1\r\nHost: a\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n", 5_000)]
    public async Task Connections_that_wait(string request, int most)
    {
        const int Connections = 1000;
        var warm = new EngineConnection(s_router);
        await warm.SendAsync(request);
        long held = await HeldByAsync(async () =>
        {
            var all = new EngineConnection[Connections];
            for (int i = 0; i < Connections; i++)
            {
                all[i] = new EngineConnection(s_router);
                await all[i].SendAsync(request);
                all[i].TakeAnswer();
            }

            return all;
        });
        Assert.True(held / Connections < most, $"{held / Connections:N0} bytes each"); // the two pipes of the test included
    }
}

[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;
