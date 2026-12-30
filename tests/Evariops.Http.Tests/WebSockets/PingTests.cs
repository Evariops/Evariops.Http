using System.Text;
using Evariops.Http.Hosting;
using Evariops.Http.WebSockets;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.WebSockets;

/// <summary>A client may say nothing for as long as it likes, but has to be there: it is asked after half a minute of silence, and has as long to say anything.</summary>
public sealed class PingTests
{
    private static readonly byte[] s_ping = [0x89, 0], s_pong = [0x8A, 0x80, 0, 0, 0, 0], s_hello = [0x81, 0x85, 0, 0, 0, 0, .. "hello"u8], s_answer = [0x81, 5, .. "hello"u8];

    private static readonly Router s_router = new Router().Map(Verb.Get, "/ws", static async exchange =>
    {
        using WebSocketLink? socket = exchange.AcceptWebSocket();
        if (socket is null)
            return;
        do
        {
            while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                socket.Write(kind, message);
        }
        while (await socket.WaitAsync());
    });

    private static async Task<EngineConnection> OpenAsync(bool isHttp2)
    {
        var connection = new EngineConnection(s_router, isHttp2);
        await connection.SendAsync(isHttp2
            ? [.. Preface, .. Frame(Headers, EndHeaders, 1, [.. Literal(":method", "CONNECT"), .. Literal(":protocol", "websocket"), 0x86, .. Literal(":path", "/ws"), .. Literal(":authority", "a")])]
            : Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"));
        connection.TakeAnswer();
        return connection;
    }

    private static Task SayAsync(EngineConnection connection, bool isHttp2, params byte[] bytes) => connection.SendAsync(isHttp2 ? Frame(Data, 0, 1, bytes) : bytes);

    /// <summary>What the WebSocket has been sent.</summary>
    private static byte[] Heard(EngineConnection connection, bool isHttp2) =>
        isHttp2 ? [.. Read(connection.TakeAnswer()).Where(static f => f is { Type: Data, Stream: 1 }).SelectMany(static f => f.Payload)] : connection.TakeAnswer();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silent_client_that_answers_is_kept(bool isHttp2)
    {
        EngineConnection connection = await OpenAsync(isHttp2);
        for (int i = 0; i < 20; i++)
        {
            connection.Wait(29);
            Assert.Empty(Heard(connection, isHttp2));
            connection.Wait(1);
            Assert.Equal(s_ping, Heard(connection, isHttp2));
            connection.Wait(29);
            await SayAsync(connection, isHttp2, i % 2 == 0 ? s_pong : s_hello); // whatever it says, it is there
            Assert.Equal(i % 2 == 0 ? [] : s_answer, Heard(connection, isHttp2));
        }

        Assert.False(connection.Served.IsCompleted);
        Assert.Null(connection.Aborted);
    }

    /// <summary>One that has vanished without a word, as those do whose network is gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_does_not_answer_is_not_waited_for(bool isHttp2)
    {
        EngineConnection connection = await OpenAsync(isHttp2);
        connection.Wait(59);
        Assert.Equal(s_ping, Heard(connection, isHttp2));
        Assert.Null(connection.Aborted);
        connection.Wait(1);
        if (!isHttp2)
        {
            Assert.Equal(CutReasons.NoAnswer, connection.Aborted);
            await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            return;
        }

        Assert.Contains(Read(connection.TakeAnswer()), static f => f is { Type: RstStream, Stream: 1 });
        Assert.False(connection.Served.IsCompleted); // the others are not of its concern
    }

    /// <summary>A client that talks is asked nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_talks_is_not_asked(bool isHttp2)
    {
        EngineConnection connection = await OpenAsync(isHttp2);
        for (int i = 0; i < 20; i++)
        {
            await SayAsync(connection, isHttp2, s_hello);
            connection.Wait(20);
            Assert.Equal(s_answer, Heard(connection, isHttp2));
        }
    }

    /// <summary>The ping comes in the middle of what the client sends: nothing of that is lost.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 8)]
    [InlineData(true, 1)]
    [InlineData(true, 8)]
    public async Task What_had_begun_goes_on_behind_a_ping(bool isHttp2, int cut)
    {
        EngineConnection connection = await OpenAsync(isHttp2);
        await SayAsync(connection, isHttp2, s_hello[..cut]);
        connection.Wait(30);
        Assert.Equal(s_ping, Heard(connection, isHttp2));
        await SayAsync(connection, isHttp2, s_hello[cut..]);
        Assert.Equal(s_answer, Heard(connection, isHttp2));
        await connection.LeaveAsync();
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>A handler that is busy does not lose a client that it did not listen to.</summary>
    [Fact]
    public async Task A_handler_that_is_long_does_not_lose_its_client()
    {
        var goesOn = new TaskCompletionSource();
        var connection = new EngineConnection(new Router().Map(Verb.Get, "/ws", async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket()!;
            await goesOn.Task;
            while (await socket.WaitAsync())
            {
            }
        }));
        await connection.SendAsync("GET /ws HTTP/1.1\r\nHost: a\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
        connection.Wait(299);
        goesOn.SetResult();
        for (int i = 0; i < 200 && connection.TakeAnswer() is not { Length: > 0 }; i++) // the handler goes on elsewhere
            await Task.Delay(10, TestContext.Current.CancellationToken);
        connection.Wait(29); // it is asked at the soonest now
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Null(connection.Aborted);
    }
}
