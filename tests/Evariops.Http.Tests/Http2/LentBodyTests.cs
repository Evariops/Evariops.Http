using System.Buffers;
using System.Runtime.InteropServices;
using Evariops.Http.Buffers;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>
/// Bodies leave from where they are, and a stream may be over long before they have. The memory that they lie in serves nobody else until then: another client would get what is written there meanwhile.
/// </summary>
public sealed class LentBodyTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(5);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static readonly byte[] s_static = [.. Enumerable.Range(0, 50_000).Select(static i => (byte)(i * 7))];

    private static EngineConnection Connect(SlowTaker taker, int ofA = 0, int ofB = 0) => new(new Router()
        .MapGet("/a", x => x.Response.Send("text/plain"u8, Of((byte)'a', ofA)))
        .MapGet("/b", x => x.Response.Send("text/plain"u8, Of((byte)'b', ofB)))
        .MapGet("/pieces", static async x =>
        {
            x.Response.Start("text/plain"u8, -1);
            for (int i = 0; i < 100; i++)
                await x.Response.WriteAsync(Of((byte)('a' + i % 26), 777));
        })
        .MapGet("/text", x => x.Response.Text(new string('a', ofA)))
        .MapGet("/texts", async x =>
        {
            x.Response.Start("text/plain"u8, -1);
            for (int i = 0; i < 4; i++)
                await x.Response.WriteAsync(new string('a', ofA / 4));
        })
        .MapGet("/sequence", x => x.Response.Send("text/plain"u8, Halves(Of((byte)'a', ofA))))
        .MapGet("/static", static x => x.Response.SendStatic("text/plain"u8, s_static))
        .MapGet("/ends", static x =>
        {
            x.Response.Start("text/plain"u8, -1);
            ValueTask written = x.Response.WriteAsync(new ReadOnlySequence<byte>(s_static, 0, 20_000));
            Assert.True(written.IsCompleted);
            x.Response.AddTrailer("x-sum"u8, "1"u8);
        }), isHttp2: true, output: taker);

    internal static ReadOnlySequence<byte> Halves(byte[] bytes)
    {
        var first = new Segment(bytes.AsMemory(0, bytes.Length / 2), null);
        var last = new Segment(bytes.AsMemory(bytes.Length / 2), first);
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> bytes, Segment? before)
        {
            Memory = bytes;
            if (before is not null)
                (before.Next, RunningIndex) = (this, before.RunningIndex + before.Memory.Length);
        }
    }

    internal static byte[] Of(byte letter, int length)
    {
        var bytes = new byte[length];
        bytes.AsSpan().Fill(letter);
        return bytes;
    }

    private static byte[] BodyOf(byte[] all, int stream) => [.. Read(all).Where(f => f.Type == Data && f.Stream == stream).SelectMany(static f => f.Payload)];

    /// <summary>Whoever takes arrays of the pool now writes in them.</summary>
    internal static void Scribble()
    {
        for (int size = 4096; size <= 1 << 20; size *= 2)
        {
            byte[][] arrays = [.. Enumerable.Range(0, 20).Select(_ => Arrays.Shared.Rent(size))];
            foreach (byte[] array in arrays)
                array.AsSpan().Fill((byte)'z');
            foreach (byte[] array in arrays)
                Arrays.Shared.Return(array);
        }
    }

    [Theory]
    [InlineData(10_000, "nothing")] // which is copied among the frames
    [InlineData(40_000, "nothing")]
    [InlineData(40_000, "reset")]
    [InlineData(40_000, "end")]
    [InlineData(300_000, "reset")]  // more than the client takes at first: some of it waits
    [InlineData(300_000, "end")]
    public async Task What_leaves_is_nobody_elses_meanwhile(int length, string what)
    {
        var taker = new SlowTaker();
        EngineConnection connection = Connect(taker, length, 20_000);
        await connection.SendAsync(Preface);
        taker.TakeAll();
        await connection.SendAsync(Get(1, "/a"));
        Assert.True(taker.IsHeld);
        if (what == "reset")
            await connection.SendAsync(Frame(RstStream, 0, 1, [0, 0, 0, 8]));
        if (what == "end")
        {
            await connection.LeaveAsync();
            Assert.False(connection.Served.IsCompleted); // whoever has the transport next may say something there
        }

        Scribble();
        if (what != "end")
            await connection.SendAsync(Get(3, "/b"));
        Scribble();
        byte[] all = taker.TakeAll();
        if (what == "end")
            await connection.Served.WaitAsync(s_guard, Cancelled);
        Assert.Equal(Math.Min(length, 65_535), BodyOf(all, 1).Length);
        Assert.All(BodyOf(all, 1), static b => Assert.Equal((byte)'a', b));
        if (what == "reset") // else the first has taken the room of the connection, or most of it
            Assert.All(BodyOf(all, 3), static b => Assert.Equal((byte)'b', b));
    }

    /// <summary>What the server has made itself is given away with its array, which is the pool's again once it has left, and not before.</summary>
    [Theory]
    [InlineData("/text", 10_000)]
    [InlineData("/text", 60_000)]
    [InlineData("/texts", 60_000)]
    [InlineData("/sequence", 60_000)]
    public async Task What_is_given_away_is_nobody_elses_before_it_has_left(string path, int length)
    {
        var taker = new SlowTaker();
        EngineConnection connection = Connect(taker, length);
        await connection.SendAsync(Preface);
        taker.TakeAll();
        await connection.SendAsync(Get(1, path));
        var all = new List<byte>();
        while (taker.IsHeld)
        {
            Scribble();
            all.AddRange(taker.Take());
        }

        byte[] body = BodyOf([.. all], 1);
        Assert.Equal(length, body.Length);
        Assert.All(body, static b => Assert.Equal((byte)'a', b));
    }

    /// <summary>What was reset while it waited behind what leaves is in what leaves next, and not before.</summary>
    [Fact]
    public async Task What_is_to_leave_next_is_nobody_elses_either()
    {
        var taker = new SlowTaker();
        EngineConnection connection = Connect(taker, 20_000, 30_000);
        await connection.SendAsync(Preface);
        taker.TakeAll();
        await connection.SendAsync(Get(1, "/a"));
        await connection.SendAsync(Get(3, "/b"));
        await connection.SendAsync(Frame(RstStream, 0, 3, [0, 0, 0, 8]));
        Scribble();
        byte[] first = taker.Take();
        Assert.True(taker.IsHeld);
        Scribble();
        byte[] all = [.. first, .. taker.TakeAll()];
        Assert.Equal(20_000, BodyOf(all, 1).Length);
        Assert.Equal(30_000, BodyOf(all, 3).Length);
        Assert.All(BodyOf(all, 3), static b => Assert.Equal((byte)'b', b));
    }

    /// <summary>What nobody changes is copied by nobody: what is sent is the memory of the application itself.</summary>
    [Fact]
    public async Task A_static_body_is_not_copied()
    {
        var taker = new SlowTaker();
        EngineConnection connection = Connect(taker);
        await connection.SendAsync(Preface);
        taker.TakeAll();
        await connection.SendAsync(Get(1, "/static"));
        long from = taker.Held.Sum(static piece => MemoryMarshal.TryGetArray(piece, out ArraySegment<byte> array) && array.Array == s_static ? piece.Length : 0L);
        Assert.InRange(from, s_static.Length - Unsent.WorthShowing, s_static.Length);
        Assert.Equal(s_static, BodyOf(taker.TakeAll(), 1));
    }

    [Theory]
    [InlineData("/pieces", 77_700)]
    [InlineData("/ends", 20_000)]
    public async Task What_comes_in_pieces_comes_whole(string path, int length)
    {
        var taker = new SlowTaker();
        EngineConnection connection = Connect(taker);
        await connection.SendAsync(Preface);
        await connection.SendAsync(Frame(WindowUpdate, 0, 0, [0, 1, 0, 0]));
        taker.TakeAll();
        await connection.SendAsync(Get(1, path));
        await connection.SendAsync(Frame(WindowUpdate, 0, 1, [0, 1, 0, 0]));
        byte[] all = taker.TakeAll();
        byte[] body = BodyOf(all, 1);
        Assert.Equal(length, body.Length);
        if (path == "/ends")
            Assert.Equal(s_static[..length], body);
        else
            Assert.All(body.Select(static (b, i) => (b, i)), static at => Assert.Equal('a' + at.i / 777 % 26, at.b));
        (byte Type, byte Flags, int Stream, byte[] Payload) last = Read(all).Last(static f => f.Stream == 1);
        Assert.Equal(path == "/ends" ? Headers : Data, last.Type);
        Assert.True((last.Flags & EndStream) != 0);
    }
}
