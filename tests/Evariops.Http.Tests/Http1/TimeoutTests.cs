using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Http1;

/// <summary>The engine's time moves when a test says so: nothing here waits.</summary>
public sealed class TimeoutTests
{
    [Fact]
    public async Task A_head_that_does_not_end_cuts_the_connection_after_30_seconds()
    {
        var connection = new EngineConnection(new Router());
        await connection.SendAsync("GET / HTTP/1.1\r\nHost:");
        for (int second = 1; second <= 30; second++)
            connection.Clock.Look();
        Assert.Null(connection.Aborted);
        connection.Clock.Look();
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    [Fact]
    public async Task A_connection_that_waits_for_a_request_ends_when_the_server_stops()
    {
        var connection = new EngineConnection(new Router());
        connection.Stop();
        connection.Clock.Look();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Null(connection.Aborted);
    }
}
