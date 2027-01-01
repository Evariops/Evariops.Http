using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Tests;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;

namespace Evariops.Http.Resilience;

/// <summary>A value that looks at what is counted while it is read.</summary>
[Evariops.Formats.SimdJson.SimdJsonSerializable]
public sealed partial class Number
{
    internal static long Held { get; private set; }

    public int Value
    {
        get => field;
        set => (field, Held) = (value, HeldBytes.Now);
    }
}

/// <summary>What is counted of what a connection holds, whatever it does: never less than it holds, but for the little that is its own, and not much more. It is made small here: these run alone.</summary>
[Collection(nameof(Alone))]
public sealed class HeldShares : IDisposable
{
    private const int Step = 64 * 1024;

    private readonly long _most = HeldBytes.Most, _before = HeldBytes.Now;

    private long Counted => HeldBytes.Now - _before;

    public void Dispose()
    {
        HeldBytes.Most = _most;
        Assert.Equal(0, Counted);
    }

    [Fact]
    public void What_is_held_is_counted_all_along()
    {
        var random = new Random(1);
        HeldShare share = default;
        for (int i = 0; i < 100_000; i++)
        {
            long held = random.Next(4) == 0 ? random.Next(HeldShare.Own + 1) : random.Next(1 << random.Next(1, 24));
            Assert.True(share.TryHold(held));
            Assert.True(Counted >= held || held <= HeldShare.Own, $"{held:N0}, and {Counted:N0} are counted");
            Assert.True(Counted <= Math.Max(2 * held, 0) + 2 * Step, $"{held:N0}, and {Counted:N0} are counted");
        }

        Assert.True(share.TryHold(0));
    }

    /// <summary>What does not fit is not counted, what was there before still is, and there is room again once some is given back.</summary>
    [Fact]
    public void There_is_no_room_past_the_bound()
    {
        HeldBytes.Most = _before + 10 * Step;
        HeldShare one = default, other = default, small = default;
        Assert.True(one.TryHold(8 * Step));
        Assert.False(other.TryHold(3 * Step));
        Assert.Equal(8 * Step, Counted);
        Assert.True(other.TryHold(2 * Step));
        Assert.True(small.TryHold(HeldShare.Own)); // which costs nobody anything
        Assert.False(small.TryHold(HeldShare.Own + 1));
        Assert.True(one.TryHold(0));
        Assert.True(small.TryHold(HeldShare.Own + 1));
        Assert.Equal(2 * Step + 2 * HeldShare.Own, Counted); // what is small is counted more closely
        Assert.True(other.TryHold(0) && small.TryHold(0));
    }

    /// <summary>The memory is that of the process: of several servers that are told a bound, the least counts, for as long as that one runs.</summary>
    [Fact]
    public async Task A_server_may_be_told_the_bound()
    {
        HttpServer more = NewServer(HeldBytes.Default * 2), less = NewServer(20_000_000), same = NewServer(null);
        Assert.Equal(_most, HeldBytes.Most); // they do not run yet
        more.Start();
        Assert.Equal(HeldBytes.Default * 2, HeldBytes.Most);
        less.Start();
        same.Start();
        Assert.Equal(20_000_000, HeldBytes.Most);
        await less.DisposeAsync();
        Assert.Equal(HeldBytes.Default * 2, HeldBytes.Most);
        await more.DisposeAsync();
        await same.DisposeAsync();
        Assert.Equal(HeldBytes.Default, HeldBytes.Most);

        static HttpServer NewServer(long? most) => HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").UseLogger(null).Configure(o => o.Limits.MaxTotalBufferSize = most ?? o.Limits.MaxTotalBufferSize).Build();
    }

    /// <summary>
    /// A body has memory before it comes, for it not to be copied each time that there is more of it: a few times what its client has sent, whatever it says that it will send. That counts as if it had come.
    /// </summary>
    [Fact]
    public async Task A_body_has_no_memory_for_what_its_client_only_says()
    {
        var connection = new EngineConnection(new Router().MapPost("/", static async x => await x.Request.ReadWholeAsync()));
        await connection.SendAsync("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 30000000\r\n\r\n");
        Assert.Equal(0, Counted);
        await connection.SendAsync(new byte[20_000]);
        Assert.InRange(Counted, 20_000, 8 * 40_000); // an array has a power of two
        await connection.EndAsync();
    }

    /// <summary>The same over HTTP/2, until its client gives it up.</summary>
    [Fact]
    public async Task Nor_has_one_of_HTTP2()
    {
        const int Frame = 16_000;
        var connection = new EngineConnection(new Router().MapPost("/", static async x => await x.Request.ReadWholeAsync()), isHttp2: true);
        await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders, 1, [0x83, 0x86, 0x84, .. FrameClient.Literal(":authority", "a"), .. FrameClient.Literal("content-length", "30000000")])]);
        Assert.Equal(0, Counted);
        for (int i = 1; i <= 20; i++)
        {
            await connection.SendAsync(FrameClient.Frame(FrameClient.Data, 0, 1, new byte[Frame]));
            Assert.InRange(Counted, i * Frame, 8 * 2 * i * Frame);
        }

        await connection.SendAsync(FrameClient.Frame(FrameClient.RstStream, 0, 1, [0, 0, 0, 8]));
        Assert.Equal(0, Counted);
        await connection.LeaveAsync();
        await connection.Served;
    }

    /// <summary>And over HTTP/3.</summary>
    [Fact]
    public async Task Nor_has_one_of_HTTP3()
    {
        const int Frame = 16_000;
        var connection = new QuicInMemory(new Router().MapPost("/", static async x => await x.Request.ReadWholeAsync()));
        QuicInMemoryStream stream = connection.Open(window: 1000);
        await stream.SendAsync(Http3Client.Block([.. Http3Client.Request("POST", "/"), Http3Client.Literal("content-length", "30000000")]));
        await stream.TakenAsync();
        Assert.Equal(0, Counted);
        for (int i = 1; i <= 20; i++)
        {
            await stream.SendAsync(Http3Client.Frame(Http3Client.Data, new byte[Frame]));
            await stream.TakenAsync();
            Assert.InRange(Counted, i * Frame, 8 * 2 * i * Frame);
        }

        connection.Leave();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (int i = 0; i < 500 && Counted > 0; i++) // the stream ends by itself
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(0, Counted);
    }

    /// <summary>Nor is anybody refused for what was meant for the rest of it: once there is little memory, a body has that of what came.</summary>
    [Fact]
    public async Task A_body_comes_though_there_is_no_memory_beforehand()
    {
        HeldBytes.Most = _before + 5 * Step;
        var connection = new EngineConnection(new Router().MapPost("/", static async x => await x.Request.ReadWholeAsync()));
        await connection.SendAsync("POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 1000000\r\n\r\n");
        await connection.SendWholeAsync(new byte[100_000]); // eight times that is too much
        Assert.InRange(Counted, 100_000, 5 * Step);
        Assert.Empty(connection.TakeAnswer());
        _ = connection.SendWholeAsync(new byte[500_000]); // and so is this: nobody reads it
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.StartsWith("HTTP/1.1 503 ", Encoding.Latin1.GetString(connection.TakeAnswer()));
    }

    /// <summary>
    /// A response that its client gives up while some of it leaves has its memory until that has left, and counts as long: a client that asks and gives up again and again would have the server hold more than it counts.
    /// </summary>
    [Fact]
    public async Task A_response_that_is_given_up_counts_until_it_has_left()
    {
        const int Large = 1_000_000;
        var taker = new SlowTaker();
        var connection = new EngineConnection(new Router().MapGet("/", static x => x.Response.Send("text/plain"u8, new byte[Large])), isHttp2: true, output: taker);
        await connection.SendAsync(FrameClient.Preface);
        taker.TakeAll();
        await connection.SendAsync(FrameClient.Get(1, "/"));
        Assert.InRange(Counted, Large, 2 * Large);
        await connection.SendAsync(FrameClient.Frame(FrameClient.RstStream, 0, 1, [0, 0, 0, 8]));
        Assert.InRange(Counted, Large, 2 * Large);
        taker.TakeAll();
        Assert.Equal(0, Counted);
        await connection.LeaveAsync();
        await connection.Served;
    }

    /// <summary>A large JSON takes ten times its length while it is read, or is not read: a few of them would take all the memory. A small one asks nobody.</summary>
    [Fact]
    public async Task There_is_room_to_read_a_large_JSON_or_it_is_refused()
    {
        long during = 0;
        Router router = new Router().MapPost("/", async exchange =>
        {
            Number?[]? numbers = await exchange.Request.ReadJsonArrayAsync<Number>();
            during = Number.Held;
            exchange.Response.Number(numbers!.Length);
        });
        byte[] large = Body(1_200_000), small = Body(900_000);
        HeldBytes.Most = _before + 20_000_000;
        Assert.StartsWith("HTTP/1.1 200 ", await SendAsync(large));
        Assert.InRange(during - _before, 11_900_000, 14_000_000);
        Assert.Equal(0, Counted);
        HeldBytes.Most = _before + 11_000_000;
        Assert.StartsWith("HTTP/1.1 503 ", await SendAsync(large));
        Assert.Equal(0, Counted);
        Assert.StartsWith("HTTP/1.1 200 ", await SendAsync(small));
        Assert.InRange(during - _before, 0, 2_000_000);

        static byte[] Body(int length) => System.Text.Encoding.ASCII.GetBytes("[" + string.Join(',', Enumerable.Repeat("""{"Value":123456}""", length / 17)) + "]");

        async Task<string> SendAsync(byte[] body)
        {
            var connection = new EngineConnection(router);
            await connection.SendAsync($"POST / HTTP/1.1\r\nHost: a\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n");
            await Task.WhenAny(connection.SendAsync(body), connection.Served); // of one that is refused, nobody takes the end from memory
            return await connection.EndAsync();
        }
    }

    /// <summary>Who asks for more than there is counts for nothing, be it for a moment: the others have what they ask for all the time, and the bound is never passed.</summary>
    [Fact]
    public async Task Who_is_refused_is_not_in_the_way_of_the_others()
    {
        HeldBytes.Most = _before + 100 * Step;
        Assert.True(HeldBytes.TryTake(50 * Step));
        bool isOver = false;
        long granted = 0;
        Task[] refused = [.. Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                if (HeldBytes.TryTake(60 * Step))
                    Interlocked.Increment(ref granted);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];
        int others = 0, past = 0;
        for (int i = 0; i < 1_000_000; i++)
        {
            past += Counted > 100 * Step ? 1 : 0;
            if (HeldBytes.TryTake(Step))
                HeldBytes.Give(Step);
            else
                others++;
        }

        Volatile.Write(ref isOver, true);
        await Task.WhenAll(refused);
        HeldBytes.Give(50 * Step);
        Assert.Equal((0, 0, 0), (granted, others, past));
    }

    [Fact]
    public async Task Many_at_once_lose_nothing()
    {
        HeldBytes.Most = _before + 100 * Step;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(static seed => Task.Run(() =>
        {
            var random = new Random(seed);
            HeldShare share = default;
            for (int i = 0; i < 200_000; i++)
                share.TryHold(random.Next(30 * Step));
            Assert.True(share.TryHold(0));
        }, TestContext.Current.CancellationToken)));
    }
}
