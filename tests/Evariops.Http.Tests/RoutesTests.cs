using System.Buffers;
using System.Text;

namespace Evariops.Http.Tests;

/// <summary>The ways to say what serves a path, and to answer with a text.</summary>
public sealed class RoutesTests
{
    private static Task<string> AskAsync(Router router, string verb, string path, string body = "") =>
        EngineConnection.AnswerAsync(router, $"{verb} {path} HTTP/1.1\r\nHost: a\r\nContent-Length: {body.Length}\r\n\r\n{body}");

    [Theory]
    [InlineData("GET", "get")]
    [InlineData("POST", "post")]
    [InlineData("PUT", "put")]
    [InlineData("DELETE", "delete")]
    [InlineData("PATCH", "patch")]
    [InlineData("OPTIONS", "options")]
    public async Task Each_method_has_its_route(string verb, string answer)
    {
        Router router = new Router()
            .MapGet("/", static exchange => exchange.Response.Text("get"u8))
            .MapPost("/", static exchange => exchange.Response.Text("post"u8))
            .MapPut("/", static exchange => exchange.Response.Text("put"u8))
            .MapDelete("/", static exchange => exchange.Response.Text("delete"u8))
            .MapPatch("/", static exchange => exchange.Response.Text("patch"u8))
            .Map(Verb.Options, "/", static exchange => exchange.Response.Text("options"u8));
        Assert.EndsWith("\r\n\r\n" + answer, await AskAsync(router, verb, "/"));
    }

    /// <summary>One that waits is waited for, by each method: were it taken for one that does not, its response would come after the end of the request.</summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("OPTIONS")]
    public async Task A_handler_that_waits_is_waited_for(string verb)
    {
        Router router = new Router()
            .MapGet("/", async exchange => await SlowlyAsync(exchange))
            .MapPost("/", async exchange => await SlowlyAsync(exchange))
            .MapPut("/", async exchange => await SlowlyAsync(exchange))
            .MapDelete("/", async exchange => await SlowlyAsync(exchange))
            .MapPatch("/", async exchange => await SlowlyAsync(exchange))
            .Map(Verb.Options, "/", async exchange => await SlowlyAsync(exchange));
        Assert.EndsWith("\r\n\r\nlength 3", await AskAsync(router, verb, "/", "abc"));

        static async Task SlowlyAsync(Exchange exchange)
        {
            await exchange.Request.ReadWholeAsync(1000);
            byte[] body = exchange.Request.Body.ToArray();
            await Task.Delay(20);
            exchange.Response.Text($"length {body.Length}");
        }
    }

    [Fact]
    public async Task A_method_may_be_the_handler()
    {
        Router router = new Router().MapGet("/now", Now).MapGet("/later", Later);
        Assert.EndsWith("\r\n\r\nnow", await AskAsync(router, "GET", "/now"));
        Assert.EndsWith("\r\n\r\nlater", await AskAsync(router, "GET", "/later"));

        static void Now(Exchange exchange) => exchange.Response.Text("now"u8);

        static async ValueTask Later(Exchange exchange)
        {
            await Task.Yield();
            exchange.Response.Text("later"u8);
        }
    }

    /// <summary>Whether it waits or not: what it throws is told to the same, and the client gets a 500.</summary>
    [Fact]
    public async Task A_handler_that_fails_at_once_has_failed()
    {
        Router router = new Router().MapGet("/", static exchange =>
        {
            if (exchange.Request.Query.IsEmpty)
                throw new InvalidOperationException("on purpose");
        });
        Assert.StartsWith("HTTP/1.1 500 ", await AskAsync(router, "GET", "/"));
    }

    [Theory]
    [InlineData("/files")]
    [InlineData("/files/")]
    public async Task Files_are_below_their_path(string path)
    {
        string directory = Directory.CreateTempSubdirectory("evariops-routes-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "page.txt"), "page", TestContext.Current.CancellationToken);
            Router router = new Router().MapFiles(path, directory);
            Assert.EndsWith("\r\n\r\npage", await AskAsync(router, "GET", "/files/page.txt"));
            Assert.StartsWith("HTTP/1.1 404 ", await AskAsync(router, "GET", "/files"));
            Assert.StartsWith("HTTP/1.1 404 ", await AskAsync(router, "GET", "/filespage.txt"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void A_route_has_a_path_and_a_handler()
    {
        var router = new Router();
        Assert.Throws<ArgumentException>(() => router.MapGet("nowhere", static exchange => exchange.Response.SendStatus(204)));
        Assert.Throws<ArgumentNullException>(() => router.MapGet(null!, static exchange => exchange.Response.SendStatus(204)));
        Assert.Throws<ArgumentNullException>(() => router.MapGet("/", (Handler)null!));
        Assert.Throws<ArgumentNullException>(() => router.MapGet("/", (Action<Exchange>)null!));
        Assert.Throws<ArgumentNullException>(() => ((Router)null!).MapGet("/", static exchange => exchange.Response.SendStatus(204)));
    }

    // ---- Texts ----------------------------------------------------------------------------------------------

    /// <summary>Around the length from which a text is encoded elsewhere than on the stack.</summary>
    [Theory]
    [InlineData("", 1)]
    [InlineData("Hello!", 1)]
    [InlineData("a", 170)]
    [InlineData("a", 171)]
    [InlineData("€", 170)]
    [InlineData("€", 171)]
    [InlineData("é😀", 5_000)]
    public async Task A_text_is_in_UTF8(string piece, int times)
    {
        string text = string.Concat(Enumerable.Repeat(piece, times));
        string ofString = await EngineConnection.AnswerAsync(new Router().MapGet("/", exchange => exchange.Response.Text(text)), "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        string ofBytes = await EngineConnection.AnswerAsync(new Router().MapGet("/", exchange => exchange.Response.Text(Encoding.UTF8.GetBytes(text))), "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.Contains("\r\nContent-Type: text/plain; charset=utf-8\r\n", ofString);
        Assert.Contains($"\r\nContent-Length: {Encoding.UTF8.GetByteCount(text)}\r\n", ofString);
        Assert.Equal(text, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(ofString[(ofString.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..])));
        Assert.Equal(WithoutDate(ofBytes), WithoutDate(ofString));
    }

    [Fact]
    public async Task A_text_has_the_status_that_it_is_given()
    {
        string answer = await EngineConnection.AnswerAsync(new Router().MapGet("/", static exchange =>
        {
            exchange.Response.Status = 418;
            exchange.Response.Text("I'm a teapot");
        }), "GET / HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 418 ", answer);
        Assert.EndsWith("\r\n\r\nI'm a teapot", answer);
    }

    private static string WithoutDate(string answer)
    {
        int at = answer.IndexOf("Date: ", StringComparison.Ordinal);
        return answer.Remove(at, answer.IndexOf('\r', at) - at);
    }
}
