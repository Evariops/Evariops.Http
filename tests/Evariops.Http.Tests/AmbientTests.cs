using System.Globalization;
using System.Text;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// What a handler puts around its code, as the user that it serves, the language that it writes in or what its lines of log are within (<see cref="AsyncLocal{T}"/>), is of its request. The next one of the connection may be
/// somebody else's, behind a proxy: its handler finds nothing of that, whoever calls it, and wherever.
/// </summary>
public sealed class AmbientTests
{
    private static readonly AsyncLocal<string?> s_user = new();

    private static readonly CultureInfo s_hers = new("") { NumberFormat = { NumberDecimalSeparator = "!" } };

    private static void Become(string user) => (s_user.Value, CultureInfo.CurrentCulture) = (user, s_hers);

    private static string Around => $"{s_user.Value ?? "nobody"}, {(1.5.ToString(CultureInfo.CurrentCulture) == "1!5" ? "in her language" : "in ours")}";

    private const string Nobody = "nobody, in ours";

    /// <param name="large">Of a response that the server holds until its client takes it.</param>
    private static Router Router(int large = 0) => new Router()
        .MapGet("/at/once", static x =>
        {
            Become("alice");
            x.Response.Text("alice"u8);
        })
        .MapGet("/later", async x =>
        {
            Become("alice");
            await Task.Yield();
            x.Response.Send("a/b"u8, new byte[large]);
        })
        .MapGet("/fails", static x =>
        {
            Become("alice");
            throw new InvalidOperationException("on purpose");
        })
        .MapGet("/looks", static x => x.Response.Text(Around))
        .MapGet("/looks/later", static async x =>
        {
            await Task.Yield();
            x.Response.Text(Around);
        });

    [Theory]
    [InlineData("/at/once")]
    [InlineData("/later")]
    public async Task Nothing_of_it_is_there_for_the_next_over_HTTP1(string before)
    {
        static string Get(string path) => $"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n";
        string together = await EngineConnection.AnswerAsync(Router(), Get(before) + Get("/looks") + Get("/looks/later"));
        Assert.Equal(2, together.Split($"\r\n\r\n{Nobody}").Length - 1);

        var connection = new EngineConnection(Router());
        foreach (string path in (string[])[before, "/looks", before, "/looks/later"])
            await connection.SendAsync(Get(path));
        Assert.Equal(2, (await connection.EndAsync()).Split($"\r\n\r\n{Nobody}").Length - 1);
    }

    [Theory]
    [InlineData("/at/once")]
    [InlineData("/later")]
    [InlineData("/fails")]
    public async Task Nor_over_HTTP2(string before)
    {
        var connection = new EngineConnection(Router(), isHttp2: true);
        await connection.SendAsync([.. Preface, .. FrameClient.Get(1, before), .. FrameClient.Get(3, "/looks"), .. FrameClient.Get(5, "/looks/later")]);
        await connection.SendAsync(FrameClient.Get(7, "/looks"));
        var all = new List<byte>();
        for (int i = 0; i < 1000 && Read([.. all]).Count(static f => (f.Flags & EndStream) != 0 && f.Type is Data or Headers) < 4; i++)
        {
            all.AddRange(connection.TakeAnswer());
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        foreach (int stream in (int[])[3, 5, 7])
            Assert.Equal(Nobody, BodyOf(all, stream));
    }

    private static string BodyOf(List<byte> all, int stream) => Encoding.Latin1.GetString([.. Read([.. all]).Where(f => f.Type == Data && f.Stream == stream).SelectMany(static f => f.Payload)]);

    /// <summary>One that waited for the client to take what it was sent is called by whoever sends the rest: what goes on after the response of another handler, or after that has left.</summary>
    [Fact]
    public async Task Nor_for_one_that_waited_for_the_client()
    {
        var taker = new SlowTaker();
        var connection = new EngineConnection(Router(large: 1_400_000), isHttp2: true, output: taker);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF]), .. Frame(WindowUpdate, 0, 0, [0x7F, 0, 0, 0])]);
        var all = new List<byte>(taker.TakeAll());
        await connection.SendAsync(FrameClient.Get(1, "/later"));
        for (int i = 0; i < 1000 && !taker.IsHeld; i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        await connection.SendAsync([.. FrameClient.Get(3, "/looks"), .. FrameClient.Get(5, "/looks/later")]);
        for (int i = 0; i < 1000 && (BodyOf(all, 3) == "" || BodyOf(all, 5) == ""); i++)
        {
            all.AddRange(taker.TakeAll());
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.Equal((Nobody, Nobody), (BodyOf(all, 3), BodyOf(all, 5)));
    }

    [Theory]
    [InlineData("/at/once")]
    [InlineData("/later")]
    [InlineData("/fails")]
    public async Task Nor_over_HTTP3(string before)
    {
        var quic = new QuicInMemory(Router());
        foreach (string path in (string[])["/looks", "/looks/later"])
        {
            await (await quic.AskAsync(Http3Client.Get(before))).AnswerAsync();
            Assert.Equal(Nobody, Encoding.Latin1.GetString(Http3Client.BodyOf(await (await quic.AskAsync(Http3Client.Get(path))).AnswerAsync())));
        }
    }
}
