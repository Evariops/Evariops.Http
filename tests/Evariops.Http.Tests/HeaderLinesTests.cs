using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>A field that comes in several lines has one value, that of all of them (RFC 9110, 5.2). Whoever took one alone would leave the others out without a word.</summary>
public sealed class HeaderLinesTests
{
    private static readonly Router s_router = new Router()
        .MapGet("/", static x => x.Response.Text(x.Request.TryGetHeader("X-Role"u8, out ReadOnlySpan<byte> role) ? role : "none"u8))
        .MapGet("/typed", ([FromHeader("x-role")] string? role) => role ?? "none")
        .MapGet("/number", ([FromHeader("x-role")] int role) => role)
        .MapGet("/lines", static x =>
        {
            var lines = new StringBuilder();
            for (int i = 0; i < x.Request.HeaderCount; i++)
            {
                x.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
                if (Ascii.EqualsIgnoreCase(name, "x-role"u8))
                    lines.Append('[').Append(Encoding.ASCII.GetString(value)).Append(']');
            }

            x.Response.Text(lines.ToString());
        });

    private static async Task<string> AskAsync(int version, string path, params string[] roles)
    {
        if (version == 1)
        {
            string answer = await EngineConnection.AnswerAsync(s_router, $"GET {path} HTTP/1.1\r\n{string.Concat(roles.Select(static (r, i) => $"{(i % 2 == 0 ? "X-Role" : "x-role")}: {r}\r\nx-other: {i}\r\n"))}Host: a\r\n\r\n");
            return answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        }

        if (version == 2)
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync([.. Preface, .. Frame(Headers, EndStream | EndHeaders, 1, [0x82, 0x86, .. Literal(":path", path), .. Literal(":authority", "a"), .. roles.SelectMany(static r => Literal("x-role", r))])]);
            return string.Concat(Read(connection.TakeAnswer()).Where(static f => f.Type == Data).Select(static f => Encoding.ASCII.GetString(f.Payload)));
        }

        byte[] head = Http3Client.Block([.. Http3Client.Request("GET", path), .. roles.Select(static r => Http3Client.Literal("x-role", r))]);
        return Encoding.ASCII.GetString(Http3Client.BodyOf(await (await new QuicInMemory(s_router).AskAsync(head)).AnswerAsync()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_value_is_that_of_all_the_lines(int version)
    {
        foreach (string path in (string[])["/", "/typed"])
        {
            Assert.Equal("none", await AskAsync(version, path));
            Assert.Equal("user", await AskAsync(version, path, "user"));
            Assert.Equal("user, admin", await AskAsync(version, path, "user", "admin"));
            Assert.Equal("a, b, , c", await AskAsync(version, path, "a, b", "", "c"));
        }

        Assert.Equal("7", await AskAsync(version, "/number", "7"));
        Assert.Contains("The request needs the header 'x-role': a whole number", await AskAsync(version, "/number", "7", "8"));
        Assert.Equal("[user][admin]", await AskAsync(version, "/lines", "user", "admin"));
    }

    /// <summary>The server reads them the same way itself.</summary>
    [Fact]
    public async Task It_is_so_for_the_server_too()
    {
        Router router = new Router().MapPost("/", (User user) => new User(user.Id, new string('a', 1000)));
        const string Body = "{\"id\":1,\"name\":\"Ada\"}";
        Task<string> AskAsync(string fields) => EngineConnection.AnswerAsync(router, $"POST / HTTP/1.1\r\nHost: a\r\n{fields}Content-Length: {Body.Length}\r\n\r\n{Body}");
        Assert.StartsWith("HTTP/1.1 200 ", await AskAsync("Content-Type: application/json\r\n"));
        Assert.StartsWith("HTTP/1.1 415 ", await AskAsync("Content-Type: application/json\r\nContent-Type: text/plain\r\n")); // which of them is it?
        Assert.Contains("content-encoding: br\r\n", await AskAsync("Content-Type: application/json\r\nAccept-Encoding: deflate\r\nAccept-Encoding: br\r\n"));
    }
}
