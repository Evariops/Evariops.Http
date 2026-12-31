using System.Buffers;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>What a handler may say is the same as over HTTP/1.1, and what it may not costs the connection nothing.</summary>
public sealed class ResponseTests
{
    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/fine", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "fine"u8);
            return default;
        })
        .Map(Verb.Get, "/type", static exchange =>
        {
            exchange.Response.Send("text/plain\r\nx: y"u8, "a"u8);
            return default;
        })
        .Map(Verb.Get, "/field", static exchange =>
        {
            exchange.Response.AddHeader("content-encoding"u8, "br"u8);
            exchange.Response.AddHeader("x-name"u8, "a\r\nb"u8);
            return default;
        })
        .Map(Verb.Get, "/status", static exchange =>
        {
            exchange.Response.Status = 204;
            exchange.Response.Send("text/plain"u8, "a body"u8);
            return default;
        })
        .Map(Verb.Get, "/none", static exchange =>
        {
            exchange.Response.Status = 204;
            exchange.Response.Start(default, -1);
            return default;
        })
        .Map(Verb.Get, "/pieces", static async exchange =>
        {
            exchange.Response.Start("text/plain"u8, 5);
            await exchange.Response.WriteAsync(new ReadOnlySequence<byte>("hello"u8.ToArray()));
        })
        .Map(Verb.Get, "/twice", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "first"u8);
            exchange.Response.Send("text/plain"u8, "second"u8);
            return default;
        })
        .Map(Verb.Get, "/begun", static exchange =>
        {
            exchange.Response.Start("text/plain"u8, -1);
            exchange.Response.Send("text/plain"u8, "second"u8);
            return default;
        });

    /// <summary>The status that a block of headers begins with, as this server writes it.</summary>
    private static int StatusOf(byte[] block) => block[0] == 0x88 ? 200 : (block[2] - '0') * 100 + (block[3] - '0') * 10 + block[4] - '0';

    [Theory]
    [InlineData("/type")]
    [InlineData("/field")]
    [InlineData("/status")]
    public async Task What_a_response_may_not_have_is_an_error_of_the_handler_alone(string path)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, "/fine"), .. Get(3, path), .. Get(5, "/fine")]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames = Read(connection.TakeAnswer());
        Assert.Equal([(1, 200), (3, 500), (5, 200)], frames.Where(static f => f.Type == Headers).Select(static f => (f.Stream, StatusOf(f.Payload))));
        Assert.Equal([1, 5], frames.Where(static f => f.Type == Data).Select(static f => f.Stream));
        Assert.True(frames.Single(static f => f is { Type: Headers, Stream: 3 }).Payload.AsSpan().IndexOf("br"u8) < 0);
        Assert.False(connection.Served.IsCompleted);
    }

    [Fact]
    public async Task A_status_without_a_body_ends_with_none()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, "/none")]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames = [.. Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
        Assert.Equal(204, StatusOf(frames[0].Payload));
        Assert.All(frames.Skip(1), static f => Assert.Empty(f.Payload));
        Assert.Equal(EndStream, frames[^1].Flags & EndStream);
    }

    /// <summary>Its length is told, and its body is not sent: it is whole nonetheless.</summary>
    [Fact]
    public async Task A_response_in_pieces_to_HEAD_ends_as_any_other()
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndStream | EndHeaders, 1, [.. Literal(":method", "HEAD"), 0x86, .. Literal(":path", "/pieces"), .. Literal(":authority", "a")])]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames = [.. Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
        Assert.Equal(200, StatusOf(frames[0].Payload));
        Assert.DoesNotContain(frames, static f => f.Type == RstStream);
        Assert.All(frames.Skip(1), static f => Assert.Empty(f.Payload));
        Assert.Equal(EndStream, frames[^1].Flags & EndStream);
    }

    /// <summary>A second response is an error of the handler: the client sees one head alone.</summary>
    [Theory]
    [InlineData("/twice")]
    [InlineData("/begun")]
    public async Task A_request_has_one_response(string path)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Get(1, path), .. Get(3, "/fine")]);
        List<(byte Type, byte Flags, int Stream, byte[] Payload)> frames = Read(connection.TakeAnswer());
        Assert.Equal([1, 3], frames.Where(static f => f.Type == Headers).Select(static f => f.Stream));
        Assert.DoesNotContain(frames, static f => f is { Type: Data, Stream: 1 } && f.Payload.AsSpan().SequenceEqual("second"u8));
    }
}
