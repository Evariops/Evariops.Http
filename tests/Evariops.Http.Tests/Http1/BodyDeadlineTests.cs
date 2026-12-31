using System.Buffers;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Http1;

/// <summary>A body has to come at some speed, and only while the server waits for it.</summary>
public sealed class BodyDeadlineTests
{
    private const string Post = "POST / HTTP/1.1\r\nHost: a\r\nContent-Length: 10\r\n\r\n";

    private static Router Reads(Func<Task>? then = null) => new Router().Map(Verb.Post, "/", async exchange =>
    {
        await exchange.Request.ReadWholeAsync(100);
        byte[] body = exchange.Request.Body.ToArray();
        long length = body.Length;
        if (then is not null)
            await then();
        exchange.Response.Number(length);
    });

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    public async Task A_body_that_does_not_come_cuts_the_connection(string begun)
    {
        var connection = new EngineConnection(Reads());
        await connection.SendAsync(Post);
        if (begun.Length > 0)
            await connection.SendAsync(begun);
        connection.Wait(5);
        Assert.Null(connection.Aborted);
        connection.Wait(5);
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>A byte now and then does not begin the time anew.</summary>
    [Fact]
    public async Task A_body_that_comes_byte_after_byte_cuts_the_connection()
    {
        var connection = new EngineConnection(Reads());
        await connection.SendAsync(Post);
        for (int i = 0; i < 5; i++)
        {
            await connection.SendAsync("1");
            connection.Wait(3);
        }

        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }

    /// <summary>The whole body came, in several pieces: how long the handler takes from there on is not its client's doing.</summary>
    [Fact]
    public async Task A_handler_may_take_its_time_once_the_body_is_there()
    {
        var mayEnd = new TaskCompletionSource();
        var connection = new EngineConnection(Reads(() => mayEnd.Task));
        await connection.SendAsync(Post);
        await connection.SendAsync("12345");
        await connection.SendAsync("67890");
        connection.Wait(600);
        Assert.Null(connection.Aborted);
        mayEnd.SetResult();
        Assert.EndsWith("\r\n\r\n10", await connection.EndAsync());
    }

    [Fact]
    public async Task A_handler_may_take_its_time_between_two_pieces()
    {
        TaskCompletionSource first = new(), mayGoOn = new();
        var connection = new EngineConnection(new Router().Map(Verb.Post, "/", async exchange =>
        {
            Assert.True(await exchange.Request.ReadAsync());
            long length = exchange.Request.Body.Length;
            Assert.True(await exchange.Request.ReadAsync());
            length += exchange.Request.Body.Length;
            first.SetResult();
            await mayGoOn.Task;
            while (await exchange.Request.ReadAsync())
                length += exchange.Request.Body.Length;
            exchange.Response.Number(length);
        }));
        await connection.SendAsync(Post);
        await connection.SendAsync("123");
        await connection.SendAsync("456");
        await first.Task;
        connection.Wait(600);
        Assert.Null(connection.Aborted);
        mayGoOn.SetResult();
        connection.Wait(5);
        Assert.Null(connection.Aborted); // it waits for its client again, from here on
        await connection.SendAsync("7890");
        Assert.EndsWith("\r\n\r\n10", await connection.EndAsync());
    }

    /// <summary>One that the kernel puts where it goes says nothing before all of it is there: the kernel is asked how much has come. It is as late as any other, and no sooner.</summary>
    [Theory]
    [InlineData(100, 5)]
    [InlineData(250, int.MaxValue)]
    [InlineData(100_000, int.MaxValue)]
    public void A_body_that_goes_straight_to_its_place_has_to_come_too(int bytesPerSecond, int most)
    {
        var connection = new EngineConnection(Reads()) { Come = 12_345_678 }; // of requests before this one
        connection.Clock.BodyBegins();
        connection.Clock.WaitsForFill();
        for (int i = 0; i < 600 && connection.Aborted is null; i++)
        {
            connection.Come += bytesPerSecond;
            connection.Wait(1);
            Assert.True(connection.Aborted is null || i >= most, $"{i} s");
        }

        Assert.Equal(most == int.MaxValue ? null : CutReasons.TooSlow, connection.Aborted);
        connection.Wait(61); // nothing more, though much had come
        Assert.Equal(CutReasons.TooSlow, connection.Aborted);
    }
}
