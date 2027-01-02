using System.Globalization;
using System.Text;
using Evariops.Http.Protocol;
using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// Handlers that have waited say their responses while somebody else has the connection: he writes them, from what serves one response after the other, whosever it is. Each client gets its own, whole, with the type that it
/// was said to have, and nothing of what was there before.
/// </summary>
public sealed class LateResponseTests
{
    private const int Together = 24, Rounds = 3;

    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    /// <summary>On each side of what the memory for a type has room for, and of what is copied; and the shorter behind the longer. Each is of one alone: the second time, HTTP/2 says it by its number in a table.</summary>
    private static string TypeOf(int number) => $"x/{new string((char)('a' + number % 26), 1 + (number * 37 + 90) % 130)}";

    private static byte[] BodyOf(int number)
    {
        var body = new byte[(number % 6) switch { 0 => 30_000, 1 => 5, 2 => 4096, 3 => 0, 4 => 4095, _ => 1 }];
        body.AsSpan().Fill((byte)(number + 1));
        return body;
    }

    /// <summary>Those that say something late wait for somebody to have the connection, who has it until all of them have.</summary>
    private sealed class Round : IDisposable
    {
        private readonly TaskCompletionSource _isHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CountdownEvent _begun = new(Together), _said = new(Together);

        /// <summary>Until all of them wait: they have to have the connection for that.</summary>
        public void WaitForAll() => Assert.True(_begun.Wait(s_guard, TestContext.Current.CancellationToken));

        public void Hold()
        {
            _isHeld.SetResult();
            Assert.True(_said.Wait(s_guard, TestContext.Current.CancellationToken));
        }

        public async ValueTask Say(Exchange exchange, int number)
        {
            _begun.Signal();
            await _isHeld.Task;
            byte[] type = Encoding.ASCII.GetBytes(TypeOf(number));
            if (number % 2 == 0)
                exchange.Response.Send(type, BodyOf(number));
            else
                exchange.Response.SendStatic(type, BodyOf(number));
            type.AsSpan().Clear(); // it is the handler's again
            _said.Signal();
        }

        public void Dispose()
        {
            _begun.Dispose();
            _said.Dispose();
        }
    }

    private static Router RouterOf(Round[] rounds) => new Router()
        .MapGet("/late/{round}/{number}", x =>
        {
            Assert.True(x.Request.TryGetParameter("round"u8, out int round) & x.Request.TryGetParameter("number"u8, out int number));
            return rounds[round].Say(x, number);
        })
        .MapGet("/holds/{round}", x =>
        {
            Assert.True(x.Request.TryGetParameter("round"u8, out int round));
            rounds[round].Hold();
            x.Response.Text("held"u8);
        });

    private static void IsThatOf(int number, byte[] head, byte[] body)
    {
        string said = Encoding.Latin1.GetString(head), type = TypeOf(number);
        Assert.Contains(type, said, StringComparison.Ordinal);
        Assert.DoesNotContain($"{type}{type[^1]}", said, StringComparison.Ordinal);
        Assert.True(BodyOf(number).AsSpan().SequenceEqual(body), $"{body.Length} bytes of {(body.Length > 0 ? body[0] - 1 : -1)} in the place of those of {number}");
    }

    [Fact]
    public async Task Each_has_its_own_over_HTTP2()
    {
        Round[] rounds = [.. Enumerable.Range(0, Rounds).Select(static _ => new Round())];
        var connection = new EngineConnection(RouterOf(rounds), isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Settings, 0, 0, [0, 4, 0x7F, 0xFF, 0xFF, 0xFF]), .. Frame(WindowUpdate, 0, 0, [0x7F, 0, 0, 0])]);
        int id = 1;
        for (int round = 0; round < Rounds; round++)
        {
            int first = id;
            var asked = new List<byte>();
            for (int number = round * Together; number < (round + 1) * Together; number++, id += 2)
                asked.AddRange(FrameClient.Get(id, string.Create(CultureInfo.InvariantCulture, $"/late/{round}/{number}")));
            int holds = id;
            asked.AddRange(FrameClient.Get(id, string.Create(CultureInfo.InvariantCulture, $"/holds/{round}"))); // on the thread that has the connection
            id += 2;
            await connection.SendAsync([.. asked]);
            var all = new List<byte>();
            for (long end = Environment.TickCount64 + 20_000; Read([.. all]).Count(static f => (f.Flags & EndStream) != 0 && f.Type is Data or Headers) < Together + 1 && Environment.TickCount64 < end;)
            {
                all.AddRange(connection.TakeAnswer());
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }

            List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames = Read([.. all]);
            for (int i = 0, number = round * Together; i < Together; i++, number++)
            {
                int stream = first + 2 * i;
                IsThatOf(number, frames.Single(f => f.Stream == stream && f.Type == Headers).Payload, [.. frames.Where(f => f.Stream == stream && f.Type == Data).SelectMany(static f => f.Payload)]);
            }

            Assert.Equal("held"u8, frames.Single(f => f.Stream == holds && f.Type == Data).Payload);
            rounds[round].Dispose();
        }
    }

    [Fact]
    public async Task Each_has_its_own_over_HTTP3()
    {
        Round[] rounds = [.. Enumerable.Range(0, Rounds).Select(static _ => new Round())];
        var quic = new QuicInMemory(RouterOf(rounds));
        for (int round = 0; round < Rounds; round++)
        {
            var asked = new QuicInMemoryStream[Together];
            for (int i = 0, number = round * Together; i < Together; i++, number++)
                asked[i] = await quic.AskAsync(Http3Client.Get(string.Create(CultureInfo.InvariantCulture, $"/late/{round}/{number}")));
            Round now = rounds[round];
            await Task.Factory.StartNew(() =>
            {
                now.WaitForAll();
                Lane.Turn turn;
                while (!quic.Lane.TryEnter(out turn)) // somebody may still be leaving
                    Thread.Yield();
                using (turn)
                    now.Hold();
            }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            for (int i = 0, number = round * Together; i < Together; i++, number++)
            {
                List<(long Type, byte[] Payload)> answer = await asked[i].AnswerAsync();
                IsThatOf(number, answer[0].Payload, Http3Client.BodyOf(answer));
            }

            now.Dispose();
        }
    }
}
