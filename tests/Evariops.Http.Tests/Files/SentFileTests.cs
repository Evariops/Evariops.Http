using System.Net;
using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Tests.Files;

/// <summary>The one file that a handler names, and pages of HTML: what a handler answers with that is no value.</summary>
public sealed class SentFileTests : IClassFixture<SentFileTests.Written>
{
    /// <summary>The files, left alone for long enough to have a tag and a date: once for all of these.</summary>
    public sealed class Written : IAsyncLifetime
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("evariops-sent-").FullName;

        public async ValueTask InitializeAsync()
        {
            await File.WriteAllTextAsync(Path.Combine(Root, "report.pdf"), "0123456789");
            await File.WriteAllTextAsync(Path.Combine(Root, "gone.html"), "<p>gone</p>");
            await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "below")).FullName, "one.txt"), "one");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            while (HttpDate.Now <= now)
                await Task.Delay(20);
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Root, recursive: true);
            return default;
        }
    }

    private readonly DirectoryInfo _files;
    private readonly Router _router;

    public SentFileTests(Written files)
    {
        _files = new DirectoryInfo(files.Root);
        _router = new Router()
            .MapGet("/reply", () => Reply.File(_files, "report.pdf"))
            .MapGet("/exchange", exchange => exchange.Response.SendFileAsync(_files, "report.pdf"))
            .MapPost("/posted", () => Reply.File(_files, "report.pdf"))
            .MapGet("/named", (string name) => Reply.File(_files, "report.pdf", "application/x-mine", name, cacheControl: null))
            .MapGet("/none", () => Reply.File(_files, "none.pdf", downloadName: "a.pdf"))
            .MapGet("/directory", () => Reply.File(_files, "below"))
            .MapGet("/below/{*name}", (string name) => Reply.File(_files, name))
            .MapGet("/asked", (string name) => Reply.File(new DirectoryInfo(Of("below")), name))
            .MapGet("/gone", async exchange =>
            {
                exchange.Response.Status = 410;
                await exchange.Response.SendFileAsync(_files, "gone.html");
            })
            .MapGet("/either/{id}", Reply<Spot> (int id) => id switch
            {
                1 => new Spot(1, 2),
                2 => Reply.File(_files, "report.pdf"),
                _ => Reply.Html("<p>none</p>", 404),
            })
            .MapGet("/later/{id}", async Task<Reply<Spot>> (int id) =>
            {
                await Task.Yield();
                return id == 1 ? new Spot(1, 2) : Reply.File(_files, "report.pdf");
            })
            .MapPost("/of/a/body", (Spot spot) => spot.X == 1 ? Reply.File(_files, "report.pdf") : Reply.Html("<p>é</p>"))
            .MapGet("/page", static exchange => exchange.Response.Html("<p>é</p>"))
            .MapGet("/page/bytes", static exchange => exchange.Response.Html("<p>b</p>"u8));
    }

    private string Of(string name) => Path.Combine(_files.FullName, name);

    private async Task<string> AskAsync(string path, string fields = "", string verb = "GET", string body = "") =>
        Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(await EngineConnection.AnswerAsync(_router, $"{verb} {path} HTTP/1.1\r\nHost: a\r\n{fields}Content-Length: {body.Length}\r\n\r\n{body}")));

    [Theory]
    [InlineData("/reply", "GET")]
    [InlineData("/exchange", "GET")]
    [InlineData("/posted", "POST")]
    [InlineData("/either/2", "GET")]
    [InlineData("/later/2", "GET")]
    public async Task A_file_is_sent_with_what_is_known_of_it(string path, string verb)
    {
        string answer = await AskAsync(path, verb: verb);
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        Assert.Contains("\r\nContent-Type: application/pdf\r\n", answer);
        Assert.Contains("\r\ncache-control: no-cache\r\n", answer);
        Assert.Contains("\r\netag: \"", answer);
        Assert.Contains("\r\nlast-modified: ", answer);
        Assert.Contains("\r\nContent-Length: 10\r\n", answer);
        Assert.DoesNotContain("content-disposition", answer);
        Assert.EndsWith("\r\n\r\n0123456789", answer);
    }

    /// <summary>As those of a directory: a client that has it is not sent it again, and one that has a part may ask for the rest.</summary>
    [Fact]
    public async Task A_client_is_sent_what_it_has_not()
    {
        string first = await AskAsync("/reply");
        string tag = first.Split("\r\n").Single(static l => l.StartsWith("etag: ", StringComparison.Ordinal))["etag: ".Length..];
        string again = await AskAsync("/reply", $"If-None-Match: {tag}\r\n");
        Assert.StartsWith("HTTP/1.1 304 ", again);
        Assert.EndsWith("\r\n\r\n", again);
        string rest = await AskAsync("/reply", "Range: bytes=7-\r\n");
        Assert.StartsWith("HTTP/1.1 206 ", rest);
        Assert.Contains("\r\ncontent-range: bytes 7-9/10\r\n", rest);
        Assert.EndsWith("\r\n\r\n789", rest);
        Assert.EndsWith("\r\n\r\n", await AskAsync("/reply", verb: "HEAD"));
    }

    /// <summary>RFC 6266: a browser saves it by its own name, whatever letters that has, and nothing of it ends the field.</summary>
    [Theory]
    [InlineData("report 2026.pdf", "attachment; filename=\"report 2026.pdf\"")]
    [InlineData("été.pdf", "attachment; filename=\"_t_.pdf\"; filename*=UTF-8''%C3%A9t%C3%A9.pdf")]
    [InlineData("a\"b\\c%41.pdf", "attachment; filename=\"a_b_c_41.pdf\"; filename*=UTF-8''a%22b%5Cc%2541.pdf")]
    [InlineData("a\r\nset-cookie: b=1", "attachment; filename=\"a__set-cookie: b=1\"; filename*=UTF-8''a%0D%0Aset-cookie%3A%20b%3D1")]
    public async Task One_that_is_to_be_saved_has_a_name(string name, string disposition)
    {
        string answer = await AskAsync("/named?name=" + Uri.EscapeDataString(name));
        Assert.StartsWith("HTTP/1.1 200 ", answer);
        Assert.Contains($"\r\ncontent-disposition: {disposition}\r\n", answer);
        Assert.Contains("\r\nContent-Type: application/x-mine\r\n", answer);
        Assert.DoesNotContain("cache-control", answer);
    }

    [Theory]
    [InlineData("/none")]
    [InlineData("/directory")]
    public async Task One_that_is_not_there_is_a_404(string path)
    {
        string answer = await AskAsync(path);
        Assert.StartsWith("HTTP/1.1 404 ", answer);
        Assert.DoesNotContain("content-disposition", answer);
        Assert.EndsWith("\r\n\r\n", answer);
    }

    /// <summary>The name may be a client's: whatever it is, what is sent is in that directory, or below it.</summary>
    [Theory]
    [InlineData("/below/report.pdf", "0123456789")]
    [InlineData("/below/below/one.txt", "one")]
    [InlineData("/below/below%2Fone.txt", "one")]
    [InlineData("/asked?name=one.txt", "one")]
    [InlineData("/asked?name=../report.pdf", null)]
    [InlineData("/asked?name=./one.txt", null)]
    [InlineData("/asked?name=..", null)]
    [InlineData("/asked?name=", null)]
    [InlineData("/asked?name=/etc/passwd", null)]
    [InlineData("/asked?name=//etc/passwd", null)]
    [InlineData("/asked?name=a/../../report.pdf", null)]
    [InlineData("/asked?name=..%5Creport.pdf", null)]
    [InlineData("/asked?name=one.txt%00.pdf", null)]
    [InlineData("/asked?name=%EF%BF%BD", null)]
    [InlineData("/below/..%2F..%2Fetc%2Fpasswd", null)]
    public async Task Nothing_outside_of_its_directory_is_sent(string path, string? sent)
    {
        string answer = await AskAsync(path);
        Assert.StartsWith(sent is null ? "HTTP/1.1 404 " : "HTTP/1.1 200 ", answer);
        Assert.EndsWith("\r\n\r\n" + sent, answer);
        Assert.StartsWith("HTTP/1.1 404 ", await AskAsync("/asked?name=" + Uri.EscapeDataString(Of("below/one.txt")))); // not by its whole path either
        Assert.StartsWith("HTTP/1.1 404 ", await AskAsync("/asked?name=" + new string('a', 600)));
    }

    /// <summary>What a client asks of a file it asks of the one that it has: the page of an error is another.</summary>
    [Fact]
    public async Task The_page_of_an_error_is_sent_whole()
    {
        string answer = await AskAsync("/gone", "If-None-Match: *\r\nRange: bytes=0-1\r\n");
        Assert.StartsWith("HTTP/1.1 410 ", answer);
        Assert.EndsWith("\r\n\r\n<p>gone</p>", answer);
    }

    [Theory]
    [InlineData("/page", "GET", "", 200, "<p>é</p>")]
    [InlineData("/page/bytes", "GET", "", 200, "<p>b</p>")]
    [InlineData("/either/3", "GET", "", 404, "<p>none</p>")]
    [InlineData("/of/a/body", "POST", """{"X":2,"Y":0}""", 200, "<p>é</p>")]
    public async Task A_page_says_that_it_is_one(string path, string verb, string body, int status, string page)
    {
        string answer = await AskAsync(path, "Content-Type: application/json\r\n", verb, body);
        Assert.StartsWith($"HTTP/1.1 {status} ", answer);
        Assert.Contains("\r\nContent-Type: text/html; charset=utf-8\r\n", answer);
        Assert.EndsWith("\r\n\r\n" + page, answer);
    }

    [Fact]
    public async Task A_value_is_sent_as_without_them()
    {
        Assert.EndsWith("""{"X":1,"Y":2}""", await AskAsync("/either/1"));
        Assert.EndsWith("""{"X":1,"Y":2}""", await AskAsync("/later/1"));
        Assert.EndsWith("0123456789", await AskAsync("/of/a/body", "Content-Type: application/json\r\n", "POST", """{"X":1,"Y":0}"""));
    }

    /// <summary>A test may call a handler alone, and look at what it returns.</summary>
    [Fact]
    public void Two_that_say_the_same_are_equal()
    {
        Assert.Equal(Reply.File(_files, "a", downloadName: "b"), Reply.File(new DirectoryInfo(_files.FullName), "a", downloadName: "b"));
        Assert.NotEqual(Reply.File(_files, "a"), Reply.File(_files, "a", downloadName: "b"));
        Assert.NotEqual(Reply.File(_files, "a"), Reply.File(_files, "b"));
        Assert.Equal(Reply.Html("a"), Reply.Html("a"));
        Assert.NotEqual(Reply.Html("a"), Reply.Html("a", 404));
        Assert.Null(Reply.Html("a", 404).Detail);
        Assert.Null(Reply.Html("a").Location);
    }

    [Fact]
    public void What_cannot_be_sent_is_refused_at_once()
    {
        Assert.Throws<ArgumentNullException>(() => Reply.File(null!, "a"));
        Assert.Throws<ArgumentNullException>(() => Reply.File(_files, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Html("a", 204));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Html("a", 100));
    }

    /// <summary>By a server, whatever carries its connections: a large file goes piece by piece, or from the system's cache without being read.</summary>
    [Theory]
    [InlineData(HttpTransport.Automatic)]
    [InlineData(HttpTransport.Sockets)]
    public async Task A_large_one_comes_whole(HttpTransport transport)
    {
        byte[] large = [.. Enumerable.Range(0, 3_000_000).Select(static i => (byte)(i * 31 >> 3))];
        await File.WriteAllBytesAsync(Of("large-" + transport), large, TestContext.Current.CancellationToken);
        await using HttpServer server = new HttpServer(new HttpServerOptions { Transport = transport, Logger = null }).Listen(new IPEndPoint(IPAddress.Loopback, 0)).MapGet("/large", () => Reply.File(_files, "large-" + transport));
        server.Start();
        using var client = new HttpClient();
        Assert.Equal(large, await client.GetByteArrayAsync($"http://{server.Addresses[0]}/large", TestContext.Current.CancellationToken));
    }
}
