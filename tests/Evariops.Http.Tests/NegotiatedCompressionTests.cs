using System.IO.Compression;
using System.Net;
using System.Text;
using Evariops.Http.Compression;
using ManagedCompressions.Zstd;

namespace Evariops.Http.Tests;

/// <summary>JSON and pages are compressed as their client asks, and by what it would rather have.</summary>
public sealed class NegotiatedCompressionTests
{
    private static readonly User[] s_users = [.. Enumerable.Range(0, 50).Select(static i => new User(i, "Ada " + i))];

    private static readonly byte[] s_noise = Noise();

    private static byte[] Noise()
    {
        var bytes = new byte[2000];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private static readonly string s_page = string.Concat(Enumerable.Repeat("<p>é</p>", 100)), s_largePage = string.Concat(Enumerable.Repeat(s_page, 100));

    private static readonly Router s_router = new Router()
        .MapGet("/users", () => s_users)
        .MapGet("/exchange", static x => x.Response.Json(s_users.AsSpan()))
        .MapGet("/page", () => Reply.Html(s_page))
        .MapGet("/large", () => Reply.Html(s_largePage))
        .MapGet("/small", () => s_users[0])
        .MapGet("/secret", static x =>
        {
            x.Response.MayBeCompressed = false;
            x.Response.Json(s_users.AsSpan());
        })
        .MapGet("/noise", static x => x.Response.Html(s_noise))
        .MapGet("/bytes", static x => x.Response.Send("application/json"u8, Encoding.UTF8.GetBytes(s_page)));

    private sealed record Answer(string? Coding, string? Vary, string Body);

    private static async Task<Answer> AskAsync(string path, string? accepted, bool compresses = true)
    {
        var connection = new EngineConnection(s_router);
        connection.Clock.CompressesResponses = compresses;
        await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\n{(accepted is null ? "" : $"Accept-Encoding: {accepted}\r\n")}\r\n");
        string answer = await connection.EndAsync();
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        int end = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string[] fields = answer[..end].Split("\r\n");
        byte[] body = Encoding.Latin1.GetBytes(answer[(end + 4)..]);
        Assert.Contains($"Content-Length: {body.Length}", fields);
        string? coding = FieldOf("content-encoding: ");
        using Stream read = coding switch
        {
            "zstd" => Zstandard(new MemoryStream(body)),
            "br" => new BrotliStream(new MemoryStream(body), CompressionMode.Decompress),
            "gzip" => new GZipStream(new MemoryStream(body), CompressionMode.Decompress),
            _ => new MemoryStream(body),
        };
        using var whole = new MemoryStream();
        await read.CopyToAsync(whole, TestContext.Current.CancellationToken);
        return new(coding, FieldOf("vary: "), Encoding.UTF8.GetString(whole.ToArray()));

        string? FieldOf(string name) => fields.SingleOrDefault(l => l.StartsWith(name, StringComparison.Ordinal))?[name.Length..];
    }

    /// <summary>Read by another than who wrote it, where .NET has one.</summary>
    private static Stream Zstandard(Stream body) =>
#if NET11_0_OR_GREATER
        new ZstandardStream(body, CompressionMode.Decompress);
#else
        new ZstdStream(body, CompressionMode.Decompress);
#endif

    [Theory]
    [InlineData("/users")]
    [InlineData("/exchange")]
    [InlineData("/page")]
    public async Task What_the_server_writes_is_compressed_as_its_client_asks(string path)
    {
        Answer plain = await AskAsync(path, null);
        Assert.Equal((null, null), (plain.Coding, plain.Vary));
        Assert.Equal(new Answer("gzip", "accept-encoding", plain.Body), await AskAsync(path, "gzip, deflate, br, zstd"));
        Assert.Equal(new Answer("zstd", "accept-encoding", plain.Body), await AskAsync(path, "gzip;q=0.5, br;q=0.5, zstd"));
        Assert.Equal(new Answer("br", "accept-encoding", plain.Body), await AskAsync(path, "gzip;q=0.5, br"));
        Assert.Equal(new Answer("gzip", "accept-encoding", plain.Body), await AskAsync(path, "gzip"));
        Assert.Equal(new Answer("gzip", "accept-encoding", plain.Body), await AskAsync(path, "br;q=0.5, gzip"));
        Assert.Equal(plain, await AskAsync(path, "deflate, compress"));
        Assert.Equal(plain, await AskAsync(path, "identity"));
    }

    [Theory]
    [InlineData("gzip, br", "br")]
    [InlineData("gzip, br;q=0.9", "gzip")]
    [InlineData("gzip, br, zstd", "zstd")]
    [InlineData("gzip, br, zstd;q=0.9", "br")]
    public async Task A_large_one_is_compressed_by_the_one_that_makes_less_of_it(string accepted, string coding) => Assert.Equal(new Answer(coding, "accept-encoding", s_largePage), await AskAsync("/large", accepted));

    /// <summary>What would gain nothing, what somebody has said not to, and bytes that the server does not know.</summary>
    [Theory]
    [InlineData("/small")]
    [InlineData("/secret")]
    [InlineData("/bytes")]
    public async Task The_rest_is_left_as_it_is(string path) => Assert.Equal(await AskAsync(path, null), await AskAsync(path, "br, gzip"));

    [Fact]
    public async Task One_that_would_be_longer_is_left_as_it_is()
    {
        foreach (string accepted in (string[])["zstd", "br", "gzip"])
        {
            Answer answer = await AskAsync("/noise", accepted);
            Assert.Equal((null, "accept-encoding"), (answer.Coding, answer.Vary)); // another client may have another answer
            Assert.Equal((await AskAsync("/noise", null)).Body, answer.Body);
        }
    }

    /// <summary>A browser has no room for a window of more than 8 MB (RFC 9659): what it has to keep of a body of 20 is less.</summary>
    [Fact]
    public async Task A_client_has_little_to_keep_to_read_Zstandard()
    {
        var body = new byte[20 << 20];
        var connection = new EngineConnection(new Router().MapGet("/", x => x.Response.SendCompressed("text/plain"u8, body)));
        await connection.SendAsync("GET / HTTP/1.1\r\nHost: a\r\nAccept-Encoding: zstd\r\n\r\n");
        string answer = await connection.EndAsync();
        Assert.Contains("content-encoding: zstd\r\n", answer);
        byte[] compressed = Encoding.Latin1.GetBytes(answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);

        // Piece by piece, by who refuses a larger window
        await using var read = new ZstdStream(new MemoryStream(compressed), new ZstdDecompressionOptions { MaxWindowLog = 23 });
        using var whole = new MemoryStream();
        await read.CopyToAsync(whole, TestContext.Current.CancellationToken);
        Assert.True(whole.ToArray().AsSpan().SequenceEqual(body));
    }

    [Fact]
    public async Task A_server_may_be_told_not_to()
    {
        Assert.Null((await AskAsync("/users", "br", compresses: false)).Coding);
        foreach (bool compresses in (bool[])[true, false])
        {
            await using HttpServer server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").UseRouter(s_router).UseLogger(null).Configure(o => o.CompressesResponses = compresses).Build();
            server.Start();
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip");
            using HttpResponseMessage answer = await client.GetAsync($"http://{server.Addresses[0]}/users", TestContext.Current.CancellationToken);
            Assert.Equal(compresses ? ["gzip"] : [], answer.Content.Headers.ContentEncoding);
        }
    }

    /// <summary>What a handler says of its response is not said of the next one.</summary>
    [Fact]
    public async Task One_that_says_no_says_it_for_itself()
    {
        string answers = await EngineConnection.AnswerAsync(s_router, "GET /secret HTTP/1.1\r\nHost: a\r\nAccept-Encoding: br\r\n\r\nGET /users HTTP/1.1\r\nHost: a\r\nAccept-Encoding: br\r\n\r\n");
        Assert.Equal(2, answers.Split("content-encoding: br").Length);
        Assert.True(answers.IndexOf("content-encoding", StringComparison.Ordinal) > answers.LastIndexOf("HTTP/1.1 200", StringComparison.Ordinal));
    }

    /// <summary>RFC 9110, 12.5.3. Of those that are the same to the client, the one that is best for so many bytes: below 16 KB, from there on, and from 64 KB on.</summary>
    [Theory]
    [InlineData("br", ResponseCompression.Coding.Brotli)]
    [InlineData("BR", ResponseCompression.Coding.Brotli)]
    [InlineData("gzip, br", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Brotli)]
    [InlineData("gzip;q=0.8, br;q=0.8", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Brotli)]
    [InlineData("gzip;q=0.8, br;q=0.9", ResponseCompression.Coding.Brotli)]
    [InlineData("gzip;q=1.0, br;q=0.9", ResponseCompression.Coding.Gzip)]
    [InlineData("br;q=0, gzip", ResponseCompression.Coding.Gzip)]
    [InlineData("br ; q=0.2 ,gzip ; Q=0.3", ResponseCompression.Coding.Gzip)]
    [InlineData("*", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Brotli)]
    [InlineData("br;q=0, *", ResponseCompression.Coding.Gzip)]
    [InlineData("gzip, *;q=0", ResponseCompression.Coding.Gzip)]
    [InlineData("*;q=0", ResponseCompression.Coding.None)]
    [InlineData("identity, br;q=0.5", ResponseCompression.Coding.None)]
    [InlineData("identity;q=0.5, br", ResponseCompression.Coding.Brotli)]
    [InlineData("identity;q=0", ResponseCompression.Coding.None)]
    [InlineData("gzip;q=0", ResponseCompression.Coding.None)]
    [InlineData("deflate, compress, xbr, brx", ResponseCompression.Coding.None)]
    [InlineData("zstd", ResponseCompression.Coding.Zstandard)]
    [InlineData("gzip, deflate, br, zstd", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Zstandard)]
    [InlineData("ZSTD;q=0.8, br;q=0.8, gzip;q=0.8", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Zstandard)]
    [InlineData("br, zstd", ResponseCompression.Coding.Zstandard)]
    [InlineData("zstd, br, gzip;q=0.9", ResponseCompression.Coding.Zstandard)]
    [InlineData("zstd;q=0.8, gzip;q=0.9", ResponseCompression.Coding.Gzip)]
    [InlineData("zstd;q=0.8, gzip, br", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Brotli)]
    [InlineData("zstd;q=0, gzip", ResponseCompression.Coding.Gzip)]
    [InlineData("zstd;q=0", ResponseCompression.Coding.None)]
    [InlineData("identity, zstd;q=0.5", ResponseCompression.Coding.None)]
    [InlineData("zstd, *", ResponseCompression.Coding.Gzip, ResponseCompression.Coding.Zstandard)]
    [InlineData("gzip;q=0, br;q=0, *", ResponseCompression.Coding.None)]
    [InlineData("br;q=many", ResponseCompression.Coding.Brotli)]
    [InlineData(" , ,", ResponseCompression.Coding.None)]
    [InlineData("", ResponseCompression.Coding.None)]
    internal void The_client_has_what_it_would_rather_have(string accepted, ResponseCompression.Coding ofFew, ResponseCompression.Coding? ofMore = null, ResponseCompression.Coding? ofMany = null)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(accepted);
        Assert.Equal(ofFew, ResponseCompression.Choose(bytes, 16 * 1024 - 1));
        Assert.Equal(ofMore ?? ofFew, ResponseCompression.Choose(bytes, 16 * 1024));
        Assert.Equal(ofMore ?? ofFew, ResponseCompression.Choose(bytes, 64 * 1024 - 1));
        Assert.Equal(ofMany ?? ofMore ?? ofFew, ResponseCompression.Choose(bytes, 64 * 1024));
    }
}
