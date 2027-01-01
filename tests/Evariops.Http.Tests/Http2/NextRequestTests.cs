using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests.Http2;

/// <summary>A stream serves one request after the other, and how the one before has ended is nothing to the next.</summary>
public sealed class NextRequestTests
{
    private static readonly Router s_router = new Router()
        .MapGet("/looks", static x => x.Response.Text(x.ClientLeft.IsCancellationRequested ? "its client has left"u8 : "its client is there"u8))
        .MapGet("/large", static x => x.Response.Send("text/plain"u8, new byte[200_000]))
        .MapPost("/post", static x => x.Response.Text("posted"u8))
        .MapGet("/fails", static async x =>
        {
            x.Response.Start("text/plain"u8, 10);
            await x.Response.WriteAsync("half"u8.ToArray());
            throw new InvalidOperationException("on purpose");
        });

    private static byte[] Post(int id) => Frame(Headers, EndHeaders, id, [0x83, 0x86, .. Literal(":path", "/post"), .. Literal(":authority", "a")]);

    private static byte[] GivesUp(int id) => Frame(RstStream, 0, id, [0, 0, 0, 8]);

    [Theory]
    [InlineData("its response waits for a larger window")]
    [InlineData("it has not begun")]
    [InlineData("its response is not whole")]
    public async Task That_a_client_gave_a_request_up_is_not_told_to_the_next(string when)
    {
        var connection = new EngineConnection(s_router, isHttp2: true);
        await connection.SendAsync(Preface);
        await connection.SendAsync(when switch
        {
            "it has not begun" => [.. Post(1), .. GivesUp(1)],
            "its response is not whole" => Get(1, "/fails"),
            _ => Get(1, "/large"),
        });
        if (when == "its response waits for a larger window")
            await connection.SendAsync([.. GivesUp(1), .. Frame(WindowUpdate, 0, 0, [0x0F, 0, 0, 0])]);
        connection.TakeAnswer();
        for (int id = 3; id < 9; id += 2)
        {
            await connection.SendAsync(Get(id, "/looks"));
            Assert.Equal("its client is there"u8, Read(connection.TakeAnswer()).Single(static f => f.Type == Data).Payload);
        }
    }
}
