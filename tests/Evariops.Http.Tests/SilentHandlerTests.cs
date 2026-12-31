using Evariops.Http.Tests.Http2;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests;

/// <summary>A handler that ends without a response: the client gets one all the same, whatever the version of HTTP, of what the handler has said.</summary>
public sealed class SilentHandlerTests
{
    private static readonly Router s_router = new Router()
        .MapGet("/nothing", static _ => { })
        .MapGet("/status", static x => x.Response.Status = 410)
        .MapGet("/moved", static x =>
        {
            x.Response.Status = 302;
            x.Response.AddHeader("location"u8, "/there"u8);
        })
        .MapGet("/later", static async x =>
        {
            await Task.Yield();
            x.Response.Status = 202;
        })
        .MapGet("/wrong", static x => x.Response.Status = 99);

    /// <summary>The status, and whether the field that the handler added is there.</summary>
    private static async Task<(int Status, bool HasField)> AskAsync(int version, string path)
    {
        if (version == 1)
        {
            string answer = await EngineConnection.AnswerAsync(s_router, $"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n");
            Assert.EndsWith("\r\n\r\n", answer);
            return (int.Parse(answer.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), answer.Contains("\r\nlocation: /there\r\n", StringComparison.Ordinal));
        }

        if (version == 2)
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndStream | FrameClient.EndHeaders, 1, [0x82, 0x86, .. FrameClient.Literal(":path", path), .. FrameClient.Literal("x", "y")])]);
            var got = new List<byte>(connection.TakeAnswer());
            while (FrameClient.Read([.. got]).All(static f => f.Stream != 1))
            {
                await Task.Delay(1, TestContext.Current.CancellationToken); // its handler may not have ended
                got.AddRange(connection.TakeAnswer());
            }

            byte[] head = Assert.Single(FrameClient.Read([.. got]), static f => f.Stream == 1).Payload;
            int status = head[0] switch { 0x89 => 204, _ => int.Parse(head.AsSpan(2, 3), System.Globalization.CultureInfo.InvariantCulture) };
            return (status, head.AsSpan().IndexOf("/there"u8) >= 0 || head.AsSpan().IndexOf("location"u8) >= 0);
        }

        List<(long Type, byte[] Payload)> frames = await (await new QuicInMemory(s_router).AskAsync(Block(Request("GET", path)))).AnswerAsync();
        return (StatusOf(Assert.Single(frames).Payload), frames[0].Payload.AsSpan().IndexOf("location"u8) >= 0 || frames[0].Payload.AsSpan().IndexOf("/there"u8) >= 0);
    }

    public static MatrixTheoryData<int, (string Path, int Status, bool HasField)> Cases => new([1, 2, 3], [("/nothing", 204, false), ("/status", 410, false), ("/moved", 302, true), ("/later", 202, false), ("/wrong", 500, false)]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Its_response_is_what_it_said(int version, (string Path, int Status, bool HasField) of) => Assert.Equal((of.Status, of.HasField), await AskAsync(version, of.Path));
}
