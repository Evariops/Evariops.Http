using System.Buffers;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>A stream serves one request after the other, and how the one before has ended is nothing to the next.</summary>
public sealed class NextRequestTests
{
    private static readonly Router s_router = new Router()
        .MapGet("/looks", static x => x.Response.Text(x.ClientLeft.IsCancellationRequested ? "its client has left"u8 : "its client is there"u8))
        .MapGet("/large", static x => x.Response.Send("text/plain"u8, new byte[200_000]))
        .MapPost("/post", static x => x.Response.Text("posted"u8))
        .MapGet("/fails", static async x =>
        {
            x.Response.Start("text/plain"u8, 10);
            await x.Response.WriteAsync("half"u8.ToArray());
            throw new InvalidOperationException("on purpose");
        });

    private static byte[] Post(int id) => Frame(Headers, EndHeaders, id, [0x83, 0x86, .. Literal(":path", "/post"), .. Literal(":authority", "a")]);

    private static byte[] GivesUp(int id) => Frame(RstStream, 0, id, [0, 0, 0, 8]);

    [Theory]
    [InlineData("its response waits for a larger window")]
    [InlineData("it has not begun")]
    [InlineData("its response is not whole")]
    public async Task That_a_client_gave_a_request_up_is_not_told_to_the_next(string when)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(Preface);
        await connection.SendAsync(when switch
        {
            "it has not begun" => [.. Post(1), .. GivesUp(1)],
            "its response is not whole" => Get(1, "/fails"),
            _ => Get(1, "/large"),
        });
        if (when == "its response waits for a larger window")
            await connection.SendAsync([.. GivesUp(1), .. Frame(WindowUpdate, 0, 0, [0x0F, 0, 0, 0])]);
        connection.TakeAnswer();
        for (int id = 3; id < 9; id += 2)
        {
            await connection.SendAsync(Get(id, "/looks"));
            Assert.Equal("its client is there"u8, Read(connection.TakeAnswer()).Single(static f => f.Type == Data).Payload);
        }
    }

    /// <summary>
    /// A request that waited for its client to take what it was sent is served by whoever sends it the rest. The client says more at that very moment, and who reads that waits for the connection: the response is whole all the
    /// same, and its head comes before its body.
    /// </summary>
    [Fact]
    public async Task What_waited_is_answered_whole_while_the_reader_waits()
    {
        var taker = new SlowTaker();
        EngineConnection connection = null!;
        bool isBehind = false;
        connection = new EngineConnection(new Router()
            .MapGet("/large", static x => x.Response.Send("a/b"u8, new byte[1_400_000]))
            .MapGet("/next", x =>
            {
                isBehind = taker.Taken > 0;
                Assert.True(Task.Run(() => connection.SendAsync(Frame(Ping, 0, 0, new byte[8]))).Wait(TimeSpan.FromSeconds(5)));
                x.Response.Send("a/b"u8, "next"u8);
            }), isHttp2: true, output: taker);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF]), .. Frame(WindowUpdate, 0, 0, [0x7F, 0, 0, 0]), .. Get(1, "/large"), .. Get(3, "/next")]);
        var all = new List<byte>();
        for (int i = 0; i < 500 && !Read([.. all]).Any(static f => f.Type == Ping); i++)
        {
            all.AddRange(taker.TakeAll());
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.True(isBehind); // it was served once some of the first had left, and not as it came
        Assert.Equal([(Headers, EndHeaders, 0), (Data, EndStream, 4)], Read([.. all]).Where(static f => f.Stream == 3).Select(static f => (f.Type, f.Flags, f.Type == Data ? f.Payload.Length : 0)));
        Assert.Equal(1_400_000, Read([.. all]).Where(static f => f is { Stream: 1, Type: Data }).Sum(static f => f.Payload.Length));
    }

    /// <summary>
    /// Requests that waited for their client, and go on for a handler that held much has failed, on a thread of its own: they are served as long as what they hold is little, and the others still wait. One that asked for the
    /// largest again and again would have the server hold all of them otherwise.
    /// </summary>
    [Fact]
    public async Task What_waited_is_not_served_all_at_once()
    {
        const int Waiting = 30, Length = 600_000;
        int served = 0;
        var fails = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var taker = new SlowTaker();
        var connection = new EngineConnection(new Router()
            .MapGet("/holds", async x =>
            {
                x.Response.Start("a/b"u8, -1);
                ValueTask written = x.Response.WriteAsync(new ReadOnlySequence<byte>(new byte[3_000_000]));
                Assert.False(written.IsCompleted);
                await fails.Task;
                throw new InvalidOperationException("on purpose");
            })
            .MapGet("/made", x =>
            {
                Interlocked.Increment(ref served);
                x.Response.Send("a/b"u8, new byte[Length]);
            }), isHttp2: true, output: taker);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0, 0, 0, 0]), .. Frame(WindowUpdate, 0, 0, [0x7F, 0, 0, 0]), .. Get(1, "/holds")]);
        await connection.SendAsync([.. Enumerable.Range(1, Waiting).SelectMany(static i => Get(2 * i + 1, "/made"))]);
        Assert.Equal(0, served);
        fails.SetResult();
        for (int i = 0; i < 500 && Volatile.Read(ref served) == 0; i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.InRange(served, 1, 4);
        await connection.SendAsync(Frame(Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF])); // the client takes them from here on

        var all = new List<byte>();
        for (int i = 0; i < 500 && Read([.. all]).Count(static f => f.Type == Data && (f.Flags & EndStream) != 0) < Waiting; i++)
        {
            all.AddRange(taker.TakeAll());
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.All(Enumerable.Range(1, Waiting), n => Assert.Equal(Length, Read([.. all]).Where(f => f.Type == Data && f.Stream == 2 * n + 1).Sum(static f => f.Payload.Length)));
    }
}
