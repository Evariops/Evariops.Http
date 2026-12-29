using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>How a connection of HTTP/2 ends when nothing asks anything of it, or when the server stops.</summary>
public sealed class ConnectionLifeTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(5);

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>A connection whose request waits until it is told to end.</summary>
    private static async Task<(EngineConnection Connection, TaskCompletionSource MayEnd)> BeginAsync()
    {
        var mayEnd = new TaskCompletionSource();
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/waits", async exchange =>
        {
            await mayEnd.Task;
            exchange.Respond("text/plain"u8, "done"u8);
        }), isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, "/waits")]);
        connection.TakeAnswer();
        return (connection, mayEnd);
    }

    [Fact]
    public async Task A_connection_ends_after_a_response_that_waited_when_the_server_stops()
    {
        (EngineConnection connection, TaskCompletionSource mayEnd) = await BeginAsync();
        mayEnd.SetResult();
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == Data);
        connection.Stop();
        connection.Wait(2);
        await connection.Served.WaitAsync(s_guard, Cancelled);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == GoAway);
        Assert.Null(connection.Aborted);
    }

    [Fact]
    public async Task A_connection_that_asks_nothing_ends_after_130_seconds()
    {
        (EngineConnection connection, TaskCompletionSource mayEnd) = await BeginAsync();
        connection.Wait(600);
        Assert.False(connection.Served.IsCompleted); // its request runs
        mayEnd.SetResult();
        connection.Wait(130);
        Assert.False(connection.Served.IsCompleted);
        connection.Wait(3);
        await connection.Served.WaitAsync(s_guard, Cancelled);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == GoAway); // told, and not cut
        Assert.Null(connection.Aborted);
    }

    /// <summary>A client that always has a request under way would never be told otherwise.</summary>
    [Fact]
    public async Task A_client_is_told_that_the_server_stops_while_its_requests_run()
    {
        (EngineConnection connection, TaskCompletionSource mayEnd) = await BeginAsync();
        connection.Stop();
        connection.Wait(1);
        Assert.Contains(Read(connection.TakeAnswer()), static f => f.Type == GoAway);
        await connection.SendAsync(Get(3, "/waits"));
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: RstStream, Stream: 3, Payload: [0, 0, 0, 7] }); // it may ask another server
        Assert.False(connection.Served.IsCompleted);
        mayEnd.SetResult();
        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: Data, Stream: 1 });
        connection.Wait(2);
        await connection.Served.WaitAsync(s_guard, Cancelled);
        Assert.All(Read(connection.TakeAnswer()).Where(static f => f.Type == GoAway), static f => Assert.Equal([0, 0, 0, 1], f.Payload[..4])); // RFC 9113, 6.8: never more than was told
    }

    [Fact]
    public async Task A_client_that_takes_no_byte_of_its_response_is_cut()
    {
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Respond("text/plain"u8, new byte[1_000_000]); // more than the window of the client
            return default;
        }), isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, "/large")]);
        connection.TakeAnswer();
        connection.Wait(50);
        await connection.SendAsync(Frame(Ping, 0, 0, new byte[8])); // which says nothing of the response
        connection.Wait(5);
        Assert.Null(connection.Aborted);
        connection.Wait(15);
        Assert.NotNull(connection.Aborted);
    }

    /// <summary>A client that gives a request up now and then, for as long as its connection lasts, is no attack. One that does nothing else is.</summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(1000, true)]
    public async Task Requests_given_up_are_forgotten_in_time(int eachSecond, bool isAnAttack)
    {
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/waits", static _ => new ValueTask(new TaskCompletionSource().Task)), isHttp2: true);
        await connection.SendAsync(Preface);
        for (int i = 1; i <= 2000 && !connection.Served.IsCompleted; i++)
        {
            await connection.SendAsync([.. Get(2 * i - 1, "/waits"), .. Frame(RstStream, 0, 2 * i - 1, [0, 0, 0, 8])]);
            connection.TakeAnswer();
            if (i % eachSecond == 0)
                connection.Wait(1);
        }

        Assert.Equal(isAnAttack, connection.Served.IsCompleted);
    }
}
