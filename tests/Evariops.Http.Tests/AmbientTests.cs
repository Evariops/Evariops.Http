using System.Globalization;
using System.Text;
using Evariops.Http.Hosting;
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

    /// <summary>
    /// Whoever ends what a handler waited for goes on with the connection at once: it is another task of the application, that has something around it too. It has that still once it has done so, and the connection has seen
    /// nothing of it, nor whoever is told of the request.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Who_ends_a_wait_keeps_what_is_around_him(bool isHttp3)
    {
        TaskCompletionSource waits = new(), begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var told = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Router router = new Router().Map(Verb.Get, "/waits", x =>
        {
            Become("alice");
            Task answer = waits.Task.ContinueWith(_ => x.Response.Text("done"u8), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            begun.SetResult();
            return new ValueTask(answer);
        });
        var observer = new Observer(new HttpServerOptions { Served = (_, _) => told.SetResult(Around) }, isTls: false);

        Task<byte[]> answer;
        if (isHttp3)
        {
            var quic = new QuicInMemory(router, observer);
            answer = AnswerAsync(await quic.AskAsync(Http3Client.Get("/waits")));
        }
        else
        {
            var connection = new EngineConnection(router, isHttp2: true);
            connection.Clock.Observer = observer;
            await connection.SendAsync([.. Preface, .. FrameClient.Get(1, "/waits")]);
            answer = TakeAsync(connection);
        }

        await begun.Task;
        await Task.Delay(50, TestContext.Current.CancellationToken); // for the connection to wait for it: if it does not yet, this shows nothing
        string after = End(waits);
        Assert.Equal("done", Encoding.Latin1.GetString(await answer.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)));
        Assert.Equal("bob, in her language", after);
        Assert.Equal(Nobody, await told.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

        static async Task<byte[]> AnswerAsync(QuicInMemoryStream stream) => Http3Client.BodyOf(await stream.AnswerAsync());

        static async Task<byte[]> TakeAsync(EngineConnection connection)
        {
            var all = new List<byte>();
            while (!Read([.. all]).Any(static f => f.Type == Data && (f.Flags & EndStream) != 0))
            {
                all.AddRange(connection.TakeAnswer());
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }

            return Encoding.Latin1.GetBytes(BodyOf(all, 1));
        }

        static string End(TaskCompletionSource waits)
        {
            CultureInfo ours = CultureInfo.CurrentCulture;
            Become("bob");
            waits.SetResult();
            string after = Around;
            (s_user.Value, CultureInfo.CurrentCulture) = (null, ours);
            return after;
        }
    }
}
