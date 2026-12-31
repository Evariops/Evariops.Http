using System.Buffers;
using System.Text;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>What HTTP/2 tells otherwise than HTTP/1.1, and a handler sees the same.</summary>
public sealed class FieldTests
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            string text = $"{Encoding.Latin1.GetString(exchange.Request.Authority)}|{exchange.Request.HeaderCount}|{(exchange.Request.TryGetHeader("cookie"u8, out ReadOnlySpan<byte> cookie) ? Encoding.Latin1.GetString(cookie) : "none")}";
            exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text));
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(body.ToArray()));
            exchange.Response.AddTrailer("x-sum"u8, exchange.Request.TryGetTrailer("x-sum"u8, out ReadOnlySpan<byte> sum) ? sum : "none"u8);
        });

    private static byte[] Ask(params (string Name, string Value)[] fields) =>
        Frame(Headers, EndStream | EndHeaders, 1, [0x82, 0x86, 0x84, .. fields.SelectMany(static f => Literal(f.Name, f.Value))]);

    private static async Task<List<(byte Type, byte Flags, int Stream, byte[] Payload)>> SendAsync(params byte[][] frames)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. frames.SelectMany(static f => f)]);
        return [.. Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
    }

    [Fact]
    public async Task Cookies_in_pieces_are_one_field()
    {
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = await SendAsync(Ask((":authority", "a:80"), ("x", "1"), ("cookie", "a=b"), ("y", "2"), ("cookie", "c=d"), ("cookie", "e=f"), ("z", "3")));
        Assert.Equal("a:80|4|a=b; c=d; e=f", Encoding.Latin1.GetString(got.Single(static f => f.Type == Data).Payload));
        got = await SendAsync(Ask(("host", "b"), ("cookie", "a=b; c=d")));
        Assert.Equal("b|2|a=b; c=d", Encoding.Latin1.GetString(got.Single(static f => f.Type == Data).Payload));
    }

    /// <summary>Whether its length was told or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_body_too_large_is_refused_and_its_client_told_why(bool isLengthTold)
    {
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = await SendAsync(Frame(Headers, EndHeaders, 1, [0x83, 0x86, 0x84, .. isLengthTold ? Literal("content-length", "1001") : []]), Frame(Data, EndStream, 1, new byte[1001]));
        Assert.Equal([Headers, Data], got.Select(static f => f.Type));
        Assert.Contains("application/problem+json", Encoding.Latin1.GetString(got[0].Payload), StringComparison.Ordinal);
        Assert.Equal(EndStream, got[1].Flags);
        Assert.Equal("""{"title":"Content Too Large","status":413,"detail":"The body may have 1000 bytes at the most."}""", Encoding.UTF8.GetString(got[1].Payload));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trailers_go_both_ways(bool sends)
    {
        byte[] post = Frame(Headers, EndHeaders, 1, [0x83, 0x86, 0x84]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> got = sends
            ? await SendAsync(post, Frame(Data, 0, 1, "abc"u8.ToArray()), Frame(Headers, EndStream | EndHeaders, 1, Literal("x-sum", "294")))
            : await SendAsync(post, Frame(Data, EndStream, 1, "abc"u8.ToArray()));
        Assert.Equal([Headers, Data, Headers], got.Select(static f => f.Type));
        Assert.Equal([EndHeaders, 0, EndStream | EndHeaders], got.Select(static f => (int)f.Flags));
        Assert.Equal("abc"u8.ToArray(), got[1].Payload);
        Assert.Equal(Literal("x-sum", sends ? "294" : "none"), got[2].Payload);
    }
}
