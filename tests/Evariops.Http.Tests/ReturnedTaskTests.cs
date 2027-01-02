using System.Threading.Tasks.Sources;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// A handler may return what serves it again and again (<see cref="IValueTaskSource"/>), as what .NET pools does: that waits for somebody to ask what came of it, once, and never serves again otherwise. The server asks, whether
/// it was over already or not, and whether it has failed or not.
/// </summary>
public sealed class ReturnedTaskTests
{
    private sealed class Source : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private readonly TaskCompletionSource _isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public Task IsAsked => _isAsked.Task;

        public ValueTask Task => new(this, _core.Version);

        public void End(bool fails)
        {
            if (fails)
                _core.SetException(new InvalidOperationException("on purpose"));
            else
                _core.SetResult(true);
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref _asked);
            _isAsked.TrySetResult();
            _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    public static MatrixTheoryData<int, string, bool> All => new([1, 2, 3], ["before", "after"], [false, true]);

    [Theory]
    [MemberData(nameof(All))]
    public async Task It_is_asked_once(int version, string when, bool fails)
    {
        var source = new Source();
        Router router = new Router().Map(Verb.Get, "/", x =>
        {
            if (!fails)
                x.Response.Text("done"u8);
            if (when == "before")
                source.End(fails);
            else
                _ = EndLaterAsync();
            return source.Task;
        });

        switch (version)
        {
            case 1:
                Assert.StartsWith(fails ? "HTTP/1.1 500 " : "HTTP/1.1 200 ", await EngineConnection.AnswerAsync(router, "GET / HTTP/1.1\r\nHost: a\r\n\r\n"));
                break;
            case 2:
                var connection = new EngineConnection(router, isHttp2: true);
                await connection.SendAsync([.. Preface, .. Get(1, "/")]);
                break;
            default:
                var quic = new QuicInMemory(router);
                Assert.Equal(fails ? 500 : 200, Http3Client.StatusOf((await (await quic.AskAsync(Http3Client.Get())).AnswerAsync())[0].Payload));
                break;
        }

        await source.IsAsked.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(1, source.Asked);

        async Task EndLaterAsync()
        {
            await Task.Delay(20);
            source.End(fails);
        }
    }
}
