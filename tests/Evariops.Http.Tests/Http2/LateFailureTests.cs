using System.IO.Pipelines;
using System.Net;
using Evariops.Http.Hosting;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>What fails once a handler that waited is done, or once what was sent has left: it runs as a thread of the pool, where what is thrown ends the process. It ends the connection, and is told of.</summary>
public sealed class LateFailureTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(10);

    private readonly Logbook _told = new();

    private EngineConnection Connect(Router router, PipeWriter? output = null)
    {
        var connection = new EngineConnection(router, isHttp2: true, output: output) { Client = new IPEndPoint(IPAddress.Loopback, 5) };
        connection.Clock.Observer = new Observer(new HttpServerOptions { Logger = _told }, isTls: false);
        return connection;
    }

    private async Task AssertOverAsync(EngineConnection connection, string of)
    {
        Logbook.Line line = await _told.WaitAsync(11).WaitAsync(s_guard, TestContext.Current.CancellationToken);
        Assert.Contains(of, line.Exception!.Message, StringComparison.Ordinal);
        while (connection.Aborted is null)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(s_guard, TestContext.Current.CancellationToken);
    }

    /// <summary>The handler is done, and the response to why it has none cannot be made.</summary>
    [Fact]
    public async Task What_fails_as_a_request_ends_ends_its_connection()
    {
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EngineConnection connection = Connect(new Router().MapGet("/", async _ =>
        {
            await goesOn.Task;
            throw new RequestException(204, "on purpose") { Detail = "This has a body, and its status has none." };
        }));
        await connection.SendAsync([.. Preface, .. Get(1, "/"), .. Get(3, "/")]);
        goesOn.SetResult();
        await AssertOverAsync(connection, "204");
    }

    /// <summary>A transport that takes one thing, tells later that it has left, and then fails.</summary>
    private sealed class FailingOutput : PipeWriter
    {
        private readonly byte[] _memory = new byte[1 << 20];
        private readonly TaskCompletionSource<FlushResult> _first = new();
        private int _flushes;

        public void Left() => _first.SetResult(default);

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            _flushes++ == 0 ? new ValueTask<FlushResult>(_first.Task) : throw new InvalidOperationException("the transport fails");

        public override void Advance(int bytes)
        {
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => _memory;

        public override Span<byte> GetSpan(int sizeHint = 0) => _memory;

        public override void CancelPendingFlush()
        {
        }

        public override void Complete(Exception? exception = null)
        {
        }
    }

    [Fact]
    public async Task What_fails_behind_what_has_left_ends_its_connection()
    {
        var output = new FailingOutput();
        EngineConnection connection = Connect(new Router().MapGet("/", static x => x.Response.Text("fine"u8)), output);
        await connection.SendAsync([.. Preface, .. Get(1, "/")]); // the settings of the server are leaving: its response waits
        output.Left();
        await AssertOverAsync(connection, "the transport fails");
    }

    /// <summary>A handler passes on what another server told it, which may be nothing at all. That is refused where it is said, and its client gets the response to what has failed.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(199)]
    [InlineData(1000)]
    public async Task A_status_that_is_none_is_a_failure_of_the_handler(int status)
    {
        EngineConnection connection = Connect(new Router().MapGet("/", async _ =>
        {
            await Task.Yield();
            throw new RequestException(status, "as it was told");
        }));
        await connection.SendAsync([.. Preface, .. Get(1, "/")]);
        Assert.IsType<ArgumentOutOfRangeException>((await _told.WaitAsync(10)).Exception);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> answer = [];
        while (!answer.Exists(static f => f is { Type: Headers, Stream: 1 }))
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
            answer.AddRange(Read(connection.TakeAnswer()));
        }

        Assert.Equal([0x08, 3, .. "500"u8], answer.Single(static f => f is { Type: Headers, Stream: 1 }).Payload[..5]);
        Assert.Null(connection.Aborted);
    }
}
