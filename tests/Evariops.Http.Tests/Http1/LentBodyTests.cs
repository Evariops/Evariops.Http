using System.Text;
using Evariops.Http.Tests.Http2;
using static Evariops.Http.Tests.Http2.LentBodyTests;

namespace Evariops.Http.Tests.Http1;

/// <summary>What is sent from where it is, when the server has made it: that lies in memory of the pool, which is another response's once it has left, and not before.</summary>
public sealed class LentBodyTests
{
    private static readonly byte[] s_static = new byte[200_000];

    [Theory]
    [InlineData("/text")]
    [InlineData("/sequence")]
    [InlineData("/later")]
    public async Task What_is_given_away_is_nobody_elses_before_it_has_left(string path)
    {
        const int Length = 200_000;
        var taker = new SlowTaker();
        var connection = new EngineConnection(new Router()
            .MapGet("/text", static x => x.Response.Text(new string('a', Length)))
            .MapGet("/later", static async x =>
            {
                await Task.Yield();
                x.Response.Text(new string('a', Length));
            })
            .MapGet("/sequence", static x => x.Response.Send("text/plain"u8, Halves(Of((byte)'a', Length))))
            .MapGet("/static", static x => x.Response.SendStatic("text/plain"u8, s_static)), output: taker);
        await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n\r\nGET /static HTTP/1.1\r\nHost: a\r\n\r\n");
        for (int i = 0; i < 2; i++)
        {
            for (int wait = 0; !taker.IsHeld && wait < 500; wait++) // a handler that waits goes on elsewhere
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Scribble();
            byte[] all = taker.Take();
            int start = all.AsSpan().IndexOf("\r\n\r\n"u8) + 4;
            Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(all, 0, start));
            Assert.Equal(Length, all.Length - start);
            Assert.False(all.AsSpan(start).ContainsAnyExcept(i == 0 ? (byte)'a' : (byte)0));
        }

        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
