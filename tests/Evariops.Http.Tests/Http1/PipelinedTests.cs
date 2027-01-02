using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using static Evariops.Http.Tests.Http2.LentBodyTests;

namespace Evariops.Http.Tests.Http1;

/// <summary>Requests that come together, some of which wait: what was answered before leaves meanwhile, and nobody writes at that moment.</summary>
public sealed class PipelinedTests
{
    /// <summary>What a server writes to, that sees whether two do so at once. The first time that something leaves takes a while.</summary>
    private sealed class OneAtATime : PipeWriter
    {
        private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 0));
        private readonly TaskCompletionSource _leaves = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inside;

        /// <summary>Over while something leaves for the first time.</summary>
        public Task Leaves => _leaves.Task;

        public bool WasShared { get; private set; }

        private T Alone<T>(Func<T> act)
        {
            WasShared |= Interlocked.Increment(ref _inside) > 1;
            T result = act();
            Interlocked.Decrement(ref _inside);
            return result;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => Alone(() => _pipe.Writer.GetMemory(sizeHint));

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override void Advance(int bytes) => Alone(() =>
        {
            _pipe.Writer.Advance(bytes);
            return 0;
        });

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => Alone(() =>
        {
            if (_leaves.TrySetResult())
                Thread.Sleep(100);
            return _pipe.Writer.FlushAsync(cancellationToken);
        });

        public override bool CanGetUnflushedBytes => true;

        public override long UnflushedBytes => _pipe.Writer.UnflushedBytes;

        public override void CancelPendingFlush() => _pipe.Writer.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _pipe.Writer.Complete(exception);

        public async Task<string> ReadAllAsync()
        {
            Complete();
            ReadResult all = await _pipe.Reader.ReadAtLeastAsync(int.MaxValue);
            return Encoding.Latin1.GetString(all.Buffer.ToArray());
        }
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(byte[] bytes) => Memory = bytes;

        public Segment Add(byte[] bytes)
        {
            var next = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private static readonly string s_large = string.Concat(Enumerable.Range(0, 40_000));

    [Theory]
    [InlineData("whole")]
    [InlineData("static")]
    [InlineData("large")]
    [InlineData("pieces")]
    [InlineData("status")]
    [InlineData("body")]
    [InlineData("socket")]
    [InlineData("head")]
    [InlineData("flush")]
    [InlineData("given")]
    [InlineData("begun")]
    [InlineData("many")]
    [InlineData("fails")]
    public async Task A_handler_that_goes_on_as_the_response_before_it_leaves_waits_its_turn(string what)
    {
        var output = new OneAtATime();
        var connection = new EngineConnection(new Router()
            .MapGet("/first", static x => x.Response.Text("first"u8))
            .Map(what switch { "body" => Verb.Post, "head" => Verb.Head, _ => Verb.Get }, "/second", async x =>
            {
                await output.Leaves;
                if (what != "socket")
                    Assert.False(x.Response.HasStarted);
                switch (what)
                {
                    case "whole" or "head":
                        x.Response.Text("second"u8);
                        Assert.True(x.Response.HasStarted);
                        Assert.Throws<InvalidOperationException>(() => x.Response.Text("third"u8)); // written or not, it is said
                        break;
                    case "flush":
                        x.Response.Start("text/plain"u8, 6);
                        await x.Response.FlushAsync();
                        await x.Response.WriteAsync("second"u8);
                        break;
                    case "begun":
                        x.Response.Start("text/plain"u8, 6);
                        await Task.Delay(200); // what came before has left: nobody is there any more
                        await x.Response.WriteAsync("second"u8);
                        break;
                    case "given":
                        x.Response.Start("text/plain"u8, 6);
                        await x.Response.WriteAsync("second");
                        break;
                    case "many":
                        x.Response.Start("text/plain"u8, 6);
                        var first = new Segment("sec"u8.ToArray());
                        Segment last = first.Add("ond"u8.ToArray());
                        await x.Response.WriteAsync(new ReadOnlySequence<byte>(first, 0, last, 3));
                        break;
                    case "fails":
                        x.Response.Start("text/plain"u8, 6);
                        throw new InvalidOperationException("It has begun, and goes no further.");
                    case "static":
                        x.Response.SendStatic("text/plain"u8, "second"u8.ToArray());
                        break;
                    case "large": // it lies in several pieces
                        x.Response.Send("text/plain"u8, Halves(Encoding.ASCII.GetBytes(s_large)));
                        break;
                    case "pieces":
                        x.Response.Start("text/plain"u8, 6);
                        await x.Response.WriteAsync("sec"u8);
                        await x.Response.FlushAsync();
                        await x.Response.WriteAsync("ond"u8);
                        break;
                    case "status":
                        break;
                    case "body":
                        await x.Request.ReadWholeAsync();
                        x.Response.Text(x.Request.Body);
                        break;
                    default:
                        x.AcceptWebSocket().Dispose();
                        break;
                }
            }), output: output);
        string fields = what switch
        {
            "body" => "Expect: 100-continue\r\nContent-Length: 6\r\n",
            "socket" => "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n",
            _ => "",
        };
        await connection.SendAsync($"GET /first HTTP/1.1\r\nHost: a\r\n\r\n{what switch { "body" => "POST", "head" => "HEAD", _ => "GET" }} /second HTTP/1.1\r\nHost: a\r\n{fields}\r\n");
        await output.Leaves;
        if (what == "body")
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            await connection.SendAsync("second");
        }

        await connection.LeaveAsync();
        Task served = connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (what == "fails")
            await Assert.ThrowsAsync<InvalidOperationException>(() => served);
        else
            await served;
        string all = await output.ReadAllAsync();
        Assert.False(output.WasShared);
        string[] parts = all.Split("HTTP/1.1 ", StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith("\r\n\r\nfirst", parts[0]);
        if (what == "fails")
        {
            Assert.EndsWith("Content-Length: 6\r\n\r\n", parts[1]); // and no more: its client sees that it is not whole
            return;
        }

        Assert.Equal(what == "body" ? 3 : 2, parts.Length);
        Assert.StartsWith(what switch { "status" => "204 ", "socket" => "101 ", _ => "200 " }, parts[^1]);
        if (what == "head")
            Assert.EndsWith("Content-Length: 6\r\n\r\n", parts[^1]);
        else if (what is not ("status" or "socket"))
            Assert.True(parts[^1].EndsWith($"\r\n\r\n{(what == "large" ? s_large : "second")}", StringComparison.Ordinal), parts[^1][..Math.Min(parts[^1].Length, 300)]);
    }

    /// <summary>The handler does not wait for what it has begun, and is done: all of it is in its own response, and the next one is whole.</summary>
    [Theory]
    [InlineData("writes")]
    [InlineData("reads")]
    [InlineData("reads first")]
    public async Task What_a_handler_does_not_wait_for_is_not_in_the_next_response(string what)
    {
        var output = new OneAtATime();
        var connection = new EngineConnection(new Router()
            .MapGet("/first", static x => x.Response.Text("first"u8))
            .MapPost("/second", async x =>
            {
                await output.Leaves;
                if (what == "reads first")
                    _ = x.Request.ReadAsync();
                if (what == "writes")
                {
                    x.Response.Start("text/plain"u8, -1);
                    _ = x.Response.WriteAsync("sec"u8);
                    _ = x.Response.WriteAsync("ond");
                    _ = x.Response.FlushAsync();
                    return;
                }

                x.Response.SendStatus(413);
                if (what == "reads")
                    _ = x.Request.ReadAsync();
            }), output: output);
        const string First = "GET /first HTTP/1.1\r\nHost: a\r\n\r\n";
        await connection.SendAsync($"{First}POST /second HTTP/1.1\r\nHost: a\r\nContent-Length: 6\r\n\r\n");
        await output.Leaves;
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await connection.SendAsync("second" + First);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(output.WasShared);
        string[] parts = (await output.ReadAllAsync()).Split("HTTP/1.1 ", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, parts.Length);
        Assert.EndsWith("\r\n\r\nfirst", parts[0]);
        Assert.EndsWith(what == "writes" ? "\r\n\r\n3\r\nsec\r\n3\r\nond\r\n0\r\n\r\n" : "Content-Length: 0\r\n\r\n", parts[1]);
        Assert.StartsWith(what == "writes" ? "200" : "413", parts[1]);
        Assert.EndsWith("\r\n\r\nfirst", parts[2]);
    }

    /// <summary>A client that does not take what was answered first: the next response waits behind it, and nothing is lost.</summary>
    [Theory]
    [InlineData(100)]
    [InlineData(300_000)]
    public async Task What_the_client_has_not_taken_yet_comes_first(int length)
    {
        byte[] second = [.. Enumerable.Repeat((byte)'b', length)];
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1000, resumeWriterThreshold: 1));
        var mayGoOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new EngineConnection(new Router()
            .MapGet("/first", static x => x.Response.Text(new string('a', 5000)))
            .MapGet("/second", async x =>
            {
                await mayGoOn.Task;
                x.Response.SendStatic("text/plain"u8, second);
            }), output: pipe.Writer);
        await connection.SendAsync("GET /first HTTP/1.1\r\nHost: a\r\n\r\nGET /second HTTP/1.1\r\nHost: a\r\n\r\n");
        mayGoOn.SetResult();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await connection.LeaveAsync();
        var all = new ArrayBufferWriter<byte>();
        Task ended = connection.Served.ContinueWith(_ => pipe.Writer.Complete(), TaskScheduler.Default);
        while (await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken) is var read)
        {
            foreach (ReadOnlyMemory<byte> piece in read.Buffer)
                all.Write(piece.Span);
            pipe.Reader.AdvanceTo(read.Buffer.End);
            if (read.IsCompleted)
                break;
        }

        await ended;
        string text = Encoding.Latin1.GetString(all.WrittenSpan);
        Assert.Contains("\r\n\r\n" + new string('a', 5000) + "HTTP/1.1 200 OK\r\n", text);
        Assert.EndsWith("\r\n\r\n" + new string('b', length), text);
    }
}
