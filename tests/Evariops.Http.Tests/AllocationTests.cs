using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Http.Tests.Http2;

namespace Evariops.Http.Tests;

/// <summary>What is made for a request is for the collector to find: a small object for each, and a server under load spends its time there.</summary>
public sealed class AllocationTests
{
    private const int Together = 50;

    private static readonly Router s_router = new Router()
        .MapGet("/", static x => x.Response.Send("text/plain"u8, "Hello, World!"u8))
        .MapPost("/", CountAsync);

    /// <summary>Over HTTP/2 it waits for the body, which comes behind: what .NET keeps of it meanwhile is of a pool too.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask CountAsync(Exchange exchange)
    {
        await exchange.Request.ReadWholeAsync(100);
        exchange.Response.Number(exchange.Request.Body.Length);
    }

    private static readonly byte[] s_page = [.. Enumerable.Range(0, 2000).Select(static i => (byte)("<p>"[i % 3] + i / 300))];

    /// <summary>A compressor has tables, which are kept, and its response goes from an array of the pool.</summary>
    [Theory]
    [InlineData("zstd")]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task A_response_that_is_compressed_makes_no_object(string coding)
    {
        var connection = new EngineConnection(new Router().MapGet("/", static x => x.Response.SendCompressed("text/html"u8, s_page)));
        byte[] some = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat($"GET / HTTP/1.1\r\nHost: a\r\nAccept-Encoding: {coding}\r\n\r\n", Together)));
        long least = long.MaxValue;
        for (int i = 0; i < 200; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Task sending = connection.SendAsync(some);
            long made = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(sending.IsCompletedSuccessfully);
            least = Math.Min(least, made);
            Assert.Equal(Together, Encoding.Latin1.GetString(connection.TakeAnswer()).Split($"content-encoding: {coding}\r\n").Length - 1);
        }

        Assert.InRange(least, 0, Together * 8);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_request_makes_no_object(bool isHttp2, bool hasBody)
    {
        const int Times = 200;
        var connection = new EngineConnection(s_router, isHttp2, segment: 64 * 1024); // so that most requests need none of .NET's memory: on Windows, .NET 10 makes some anew each time
        if (isHttp2)
            await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.WindowUpdate, 0, 0, [0x3F, 0, 0, 0])]);
        byte[][] requests = [.. Enumerable.Range(0, Times).Select(i => (byte[])[.. Enumerable.Range(0, Together).SelectMany(n => One(2 * (i * Together + n) + 1))])];
        long least = long.MaxValue;
        foreach (byte[] some in requests)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Task sending = connection.SendAsync(some);
            long made = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(sending.IsCompletedSuccessfully); // the server has answered, on this thread
            least = Math.Min(least, made); // the first ones make what is kept for the others
            Assert.NotEmpty(connection.TakeAnswer());
        }

        Assert.InRange(least, 0, Together * 8); // less than an object for each
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        byte[] One(int id) => (isHttp2, hasBody) switch
        {
            (true, false) => FrameClient.Get(id, "/"),
            (true, true) => [.. FrameClient.Frame(FrameClient.Headers, FrameClient.EndHeaders, id, [0x83, 0x86, 0x84, .. FrameClient.Literal(":authority", "a")]), .. FrameClient.Frame(FrameClient.Data, FrameClient.EndStream, id, "hello"u8.ToArray())],
            (false, false) => "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(),
            _ => "POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\n\r\nhello"u8.ToArray(),
        };
    }
}
