using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Tests.Tls;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Conformance;

/// <summary>
/// What a client begins and does not end: a request, the headers of one, the hello of a handshake. Each has a bound, and may be waited for some seconds: meanwhile it counts with what all the others make the
/// server hold (<see cref="HeldBytes"/>), whose bound is made small here: these tests run alone.
/// </summary>
[Collection(nameof(Alone))]
public sealed class Beginnings(StrictIdentity strict) : IClassFixture<StrictIdentity>, IDisposable
{
    private const byte Continuation = 9;

    private readonly long _most = HeldBytes.Most, _before = HeldBytes.Now;

    private long Held => HeldBytes.Now - _before;

    public void Dispose()
    {
        HeldBytes.Most = _most;
        Assert.Equal(0, Held);
    }

    private static readonly Router s_router = new Router().Map(Verb.Get, "/", static exchange =>
    {
        exchange.Response.Send("text/plain"u8, "root"u8);
        return default;
    });

    private (WireInMemory Wire, Task Served) Connect(string what)
    {
        if (what == "TLS")
        {
            var echo = new TlsEcho(strict.Identity.Server);
            return (echo, echo.Served);
        }

        var connection = new EngineConnection(s_router, isHttp2: what == "HTTP/2");
        return (connection, connection.Served);
    }

    /// <summary>So many bytes, and what they begin wants more.</summary>
    private static byte[] Beginning(string what, int length)
    {
        switch (what)
        {
            case "HTTP/1.1":
                return Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: a\r\nX: " + new string('a', length));
            case "HTTP/2":
                List<byte> frames = [.. Preface, .. Frame(Headers, EndStream, 1, [0x82])];
                for (int left = length; left > 0; left -= 16_000)
                    frames.AddRange(Frame(Continuation, 0, 1, new byte[Math.Min(left, 16_000)]));
                return [.. frames];
            default:
                byte[] hello = [1, 0, 0xEA, 0x60, .. new byte[length]];
                return [.. hello.Chunk(16_000).SelectMany(static piece => (byte[])[22, 3, 3, (byte)(piece.Length >> 8), (byte)piece.Length, .. piece])];
        }
    }

    [Theory]
    [InlineData("HTTP/1.1", 30_000)]
    [InlineData("HTTP/2", 60_000)]
    [InlineData("TLS", 50_000)]
    public async Task What_is_begun_counts_until_its_client_has_left(string what, int length)
    {
        (WireInMemory wire, Task served) = Connect(what);
        foreach (byte[] piece in Beginning(what, length).Chunk(10_000))
            await wire.SendAsync(piece);
        Assert.False(served.IsCompleted);
        Assert.InRange(Held, length, 2 * length + HeldShare.Own);
        await wire.LeaveAsync();
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, Held);
    }

    /// <summary>Past the bound it is waited for no more, and its client is told.</summary>
    [Theory]
    [InlineData("HTTP/1.1", 30_000)]
    [InlineData("HTTP/2", 60_000)]
    [InlineData("TLS", 50_000)]
    public async Task What_is_begun_ends_when_there_is_no_room(string what, int length)
    {
        HeldBytes.Most = HeldBytes.Now;
        (WireInMemory wire, Task served) = Connect(what);
        foreach (byte[] piece in Beginning(what, length).Chunk(10_000))
        {
            if (served.IsCompleted)
                break;
            await wire.SendAsync(piece);
        }

        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        byte[] answer = wire.TakeAnswer();
        Assert.True(what switch
        {
            "HTTP/1.1" => Encoding.ASCII.GetString(answer).StartsWith("HTTP/1.1 503 ", StringComparison.Ordinal),
            "HTTP/2" => Read(answer)[^1] is { Type: GoAway, Payload: [.., 0, 0, 0, 11] },
            _ => answer is [21, _, _, 0, 2, 2, 80], // internal_error
        }, Convert.ToHexString(answer.AsSpan(0, Math.Min(answer.Length, 64))));
    }

    /// <summary>A small one is nobody's concern: whoever asks for little is served all the same.</summary>
    [Theory]
    [InlineData("HTTP/1.1")]
    [InlineData("HTTP/2")]
    [InlineData("TLS")]
    public async Task What_is_begun_and_small_is_waited_for_all_the_same(string what)
    {
        HeldBytes.Most = HeldBytes.Now;
        (WireInMemory wire, Task served) = Connect(what);
        await wire.SendAsync(Beginning(what, 10_000));
        Assert.False(served.IsCompleted);
        if (what == "HTTP/1.1")
        {
            await wire.SendAsync("\r\n\r\n"u8.ToArray());
            Assert.EndsWith("root", Encoding.ASCII.GetString(wire.TakeAnswer()));
        }

        await wire.LeaveAsync();
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
