using System.Globalization;
using System.Text;

namespace Evariops.Http.Tests;

/// <summary>Handlers that say more of their response than its value: its status, where it is, or what is wrong.</summary>
public sealed class ReplyTests
{
    private const string Json = "application/json", ProblemJson = "application/problem+json", Text = "text/plain; charset=utf-8";

    private static async Task<(int Status, string Location, string Type, string Body)> AskAsync(Router router, string target, string verb = "GET", Logbook? told = null)
    {
        var connection = new EngineConnection(router);
        if (told is not null)
            connection.Clock.Observer = new Hosting.Observer(new HttpServerOptions { Logger = told }, isTls: false);
        await connection.SendAsync($"{verb} {target} HTTP/1.1\r\nHost: a\r\n\r\n");
        string answer = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(await connection.EndAsync()));
        int end = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (int.Parse(answer.AsSpan(9, 3), CultureInfo.InvariantCulture), FieldOf("location: "), FieldOf("Content-Type: "), answer[(end + 4)..]);

        string FieldOf(string name)
        {
            string[] values = [.. answer[..end].Split("\r\n").Where(l => l.StartsWith(name, StringComparison.Ordinal)).Select(l => l[name.Length..])];
            return values.Length == 0 ? "" : Assert.Single(values);
        }
    }

    private static readonly User s_ada = new(1, "Ada");

    private const string Ada = """{"id":1,"name":"Ada","friend":null}""";

    [Fact]
    public async Task Each_has_its_status_and_what_goes_with_it()
    {
        Router router = new Router()
            .MapGet("/ok", () => Reply.Ok(s_ada))
            .MapPost("/created", () => Reply.Created("/users/1", s_ada))
            .MapPost("/created/alone", () => Reply.Created("/users/1"))
            .MapGet("/nothing", () => Reply.NoContent())
            .MapGet("/none", () => Reply.NotFound())
            .MapGet("/moved", () => Reply.RedirectElsewhere("https://a.example/?b=c&d=%20#e"))
            .MapGet("/moved/for/good", () => Reply.Redirect("/new", 308))
            .MapGet("/conflict", () => Reply.Of(409))
            .MapGet("/accepted", () => Reply.Of(202, 7))
            .MapGet("/problem", () => Reply.Problem(422, "No \"such\"\nday: é"))
            .MapGet("/problem/unknown", () => Reply.Problem(499, "?"));
        Assert.Equal((200, "", Json, Ada), await AskAsync(router, "/ok"));
        Assert.Equal((201, "/users/1", Json, Ada), await AskAsync(router, "/created", "POST"));
        Assert.Equal((201, "/users/1", "", ""), await AskAsync(router, "/created/alone", "POST"));
        Assert.Equal((204, "", "", ""), await AskAsync(router, "/nothing"));
        Assert.Equal((404, "", "", ""), await AskAsync(router, "/none"));
        Assert.Equal((302, "https://a.example/?b=c&d=%20#e", "", ""), await AskAsync(router, "/moved"));
        Assert.Equal((308, "/new", "", ""), await AskAsync(router, "/moved/for/good"));
        Assert.Equal((409, "", "", ""), await AskAsync(router, "/conflict"));
        Assert.Equal((202, "", Json, "7"), await AskAsync(router, "/accepted"));
        Assert.Equal((422, "", ProblemJson, """{"title":"Unprocessable Content","status":422,"detail":"No \"such\"\nday: é"}"""), await AskAsync(router, "/problem"));
        Assert.Equal((499, "", ProblemJson, """{"status":499,"detail":"?"}"""), await AskAsync(router, "/problem/unknown"));
        Assert.Equal((422, "", ProblemJson, ""), await AskAsync(router, "/problem", "HEAD"));
    }

    [Fact]
    public async Task Its_value_is_whatever_a_handler_may_return()
    {
        Router router = new Router()
            .MapGet("/text", () => Reply.Ok("é"))
            .MapGet("/bytes", () => Reply.Ok(new byte[] { 65 }))
            .MapGet("/true", () => Reply.Ok(true))
            .MapGet("/number", () => Reply.Ok(5L))
            .MapGet("/value", () => Reply.Ok(new Spot(1, 2)))
            .MapGet("/array", () => Reply.Ok(new[] { new Spot(1, 2) }))
            .MapGet("/list", () => Reply.Ok(Enumerable.Repeat(new Spot(1, 2), 1)))
            .MapGet("/perhaps/{n}", (int n) => Reply.Ok(n == 0 ? (int?)null : n));
        Assert.Equal((200, "", Text, "é"), await AskAsync(router, "/text"));
        Assert.Equal((200, "", "application/octet-stream", "A"), await AskAsync(router, "/bytes"));
        Assert.Equal((200, "", Json, "true"), await AskAsync(router, "/true"));
        Assert.Equal((200, "", Json, "5"), await AskAsync(router, "/number"));
        Assert.Equal((200, "", Json, """{"X":1,"Y":2}"""), await AskAsync(router, "/value"));
        Assert.Equal((200, "", Json, """[{"X":1,"Y":2}]"""), await AskAsync(router, "/array"));
        Assert.Equal((200, "", Json, """[{"X":1,"Y":2}]"""), await AskAsync(router, "/list"));
        Assert.Equal((200, "", Json, "3"), await AskAsync(router, "/perhaps/3"));
        Assert.Equal((404, "", "", ""), await AskAsync(router, "/perhaps/0"));
    }

    private static async Task<Reply<User>> Find(int id)
    {
        await Task.Yield();
        return id == 1 ? s_ada : Reply.Problem(404, "This user has left.");
    }

    /// <summary>A value and a reply without one are both a <see cref="Reply{T}"/>, wherever C# knows that one is wanted.</summary>
    [Fact]
    public async Task A_handler_gives_one_or_the_other()
    {
        Router router = new Router()
            .MapGet("/one/{id}", Reply<User> (int id) => id == 1 ? s_ada : Reply.Problem(404, "This user has left."))
            .MapGet("/two/{id}", (int id) =>
            {
                if (id == 1)
                    return s_ada;
                return Reply.Of(203, new User(id, "?"));
            })
            .MapGet("/three/{id}", (int id) => id == 1 ? Reply.Ok(s_ada) : Reply.NotFound())
            .MapGet("/four/{id}", Find)
            .MapGet("/five/{id}", async ValueTask<Reply> (int id) =>
            {
                await Task.Yield();
                return id == 1 ? Reply.NoContent() : Reply.Redirect("/five/1");
            })
            .MapGet("/six", (Exchange exchange) =>
            {
                exchange.Response.Status = 203;
                exchange.Response.AddHeader("location"u8, "/here"u8);
                return (Reply<int>)6;
            });
        const string Left = """{"title":"Not Found","status":404,"detail":"This user has left."}""";
        Assert.Equal((200, "", Json, Ada), await AskAsync(router, "/one/1"));
        Assert.Equal((404, "", ProblemJson, Left), await AskAsync(router, "/one/2"));
        Assert.Equal((200, "", Json, Ada), await AskAsync(router, "/two/1"));
        Assert.Equal((203, "", Json, """{"id":2,"name":"?","friend":null}"""), await AskAsync(router, "/two/2"));
        Assert.Equal((200, "", Json, Ada), await AskAsync(router, "/three/1"));
        Assert.Equal((404, "", "", ""), await AskAsync(router, "/three/2"));
        Assert.Equal((200, "", Json, Ada), await AskAsync(router, "/four/1"));
        Assert.Equal((404, "", ProblemJson, Left), await AskAsync(router, "/four/2"));
        Assert.Equal((204, "", "", ""), await AskAsync(router, "/five/1"));
        Assert.Equal((302, "/five/1", "", ""), await AskAsync(router, "/five/2"));
        Assert.Equal((203, "/here", Json, "6"), await AskAsync(router, "/six")); // what the exchange was told stays
    }

    /// <summary>A null within a reply is what it is without one: nothing was found, if the code says that this may be, and no place is told of what is not there. Or it is a mistake.</summary>
    [Fact]
    public async Task A_null_is_what_it_is_everywhere()
    {
        var told = new Logbook();
        Router router = new Router()
            .MapPost("/meant", (string? text) => Reply.Created("/here", text))
            .MapPost("/mistake", (string? text) => Reply.Created("/here", text!));
        Assert.Equal((201, "/here", Text, "a"), await AskAsync(router, "/meant?text=a", "POST", told));
        Assert.Equal((404, "", "", ""), await AskAsync(router, "/meant", "POST", told));
        Assert.Empty(told.Failures);
        Assert.Equal((500, "", "", ""), await AskAsync(router, "/mistake", "POST", told));
        Assert.Contains("returned null", Assert.Single(told.Failures).Exception!.Message, StringComparison.Ordinal);
    }

    /// <summary>One that says nothing leaves the exchange as it is. One that says something is a second response, which is a mistake.</summary>
    [Fact]
    public async Task A_request_has_one_response()
    {
        var told = new Logbook();
        Router router = new Router()
            .MapGet("/said", (Exchange exchange) => { exchange.Response.SendStatus(403); return default(Reply); })
            .MapGet("/unsaid", () => default(Reply))
            .MapGet("/unsaid/value", () => (Reply<User>)default(Reply))
            .MapGet("/twice", (Exchange exchange) => { exchange.Response.SendStatus(403); return Reply.Created("/here"); })
            .MapGet("/twice/value", (Exchange exchange) => { exchange.Response.SendStatus(403); return Reply.Created("/here", 1); })
            .MapGet("/twice/problem", (Exchange exchange) => { exchange.Response.SendStatus(403); return Reply.Problem(422, "?"); });
        Assert.Equal((403, "", "", ""), await AskAsync(router, "/said", told: told));
        Assert.Equal((204, "", "", ""), await AskAsync(router, "/unsaid", told: told));
        Assert.Equal((204, "", "", ""), await AskAsync(router, "/unsaid/value", told: told));
        Assert.Empty(told.Failures);
        foreach (string path in (string[])["/twice", "/twice/value", "/twice/problem"])
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(router, path, told: told)); // the connection ends by it
            Assert.Contains("has its response already", Assert.Single(told.Failures).Exception!.Message, StringComparison.Ordinal);
            told.Clear();
        }
    }

    /// <summary>What no URI has is escaped: a line in it would begin another field, and a browser goes to another site by a backslash.</summary>
    [Theory]
    [InlineData("/users/1", "/users/1")]
    [InlineData("/a b/é/😀", "/a%20b/%C3%A9/%F0%9F%98%80")]
    [InlineData("/a%20b?c=d%26e&f='(1)'#g", "/a%20b?c=d%26e&f='(1)'#g")]
    [InlineData("http://[::1]:8080/", "http://[::1]:8080/")]
    [InlineData("my-app://back?code=é", "my-app://back?code=%C3%A9")]
    [InlineData("/a\r\nset-cookie: b=c\0", "/a%0D%0Aset-cookie:%20b=c%00")]
    [InlineData("/\\a.example", "/%5Ca.example")]
    [InlineData("/ \"<>^`{|}\u007f", "/%20%22%3C%3E%5E%60%7B%7C%7D%7F")]
    [InlineData("/\t/a.example", "/%09/a.example")]
    public async Task A_place_is_one_that_a_URI_can_have(string location, string sent)
    {
        Router router = new Router().MapGet("/", () => location[0] == '/' ? Reply.Redirect(location) : Reply.RedirectElsewhere(location)).MapGet("/made", () => Reply.Created(location)).MapGet("/long", () => Reply.Redirect("/" + new string('é', 3000)));
        Assert.Equal((302, sent, "", ""), await AskAsync(router, "/"));
        Assert.Equal((201, sent, "", ""), await AskAsync(router, "/made"));
        Assert.Equal("/" + string.Concat(Enumerable.Repeat("%C3%A9", 3000)), (await AskAsync(router, "/long")).Location);
        Assert.Equal("/%EF%BF%BD", (await AskAsync(new Router().MapGet("/", static () => Reply.Redirect("/" + (char)0xd800)), "/")).Location); // half of a character
    }

    /// <summary>A client that has a say in where another goes, as after it has said who it is, <c>/login?then=...</c>, could send it to a site of its own that looks the same.</summary>
    [Theory]
    [InlineData("https://a.example/")]
    [InlineData("//a.example/")]
    [InlineData("///a.example/")]
    [InlineData("a.example")]
    [InlineData(" /a")]
    [InlineData("\\\\a.example")]
    [InlineData("javascript:alert(1)")]
    [InlineData("?a=b")]
    public void A_path_of_this_site_leads_to_no_other(string path)
    {
        Assert.Contains("RedirectElsewhere", Assert.Throws<ArgumentException>(() => Reply.Redirect(path)).Message);
        if (!path.Contains(':', StringComparison.Ordinal))
            Assert.Throws<ArgumentException>(() => Reply.RedirectElsewhere(path));
    }

    [Fact]
    public void One_that_cannot_be_is_refused_where_it_is_made()
    {
        Assert.All((int[])[199, 100, 600, 0, -1], static s => Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Of(s)));
        Assert.All((int[])[199, 600, 204, 205, 304], static s => Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Of(s, "a")));
        Assert.All((int[])[200, 399, 600], static s => Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Problem(s, "a")));
        Assert.All((int[])[200, 300, 304, 305, 306, 400], static s => Assert.Throws<ArgumentOutOfRangeException>(() => Reply.Redirect("/", s)));
        Assert.All((int[])[200, 300, 304, 305, 306, 400], static s => Assert.Throws<ArgumentOutOfRangeException>(() => Reply.RedirectElsewhere("https://a.example", s)));
        Assert.Throws<ArgumentException>(() => Reply.Redirect(""));
        Assert.Throws<ArgumentException>(() => Reply.RedirectElsewhere(""));
        Assert.Throws<ArgumentException>(() => Reply.RedirectElsewhere("/users"));
        Assert.Throws<ArgumentException>(() => Reply.RedirectElsewhere(":80"));
        Assert.Throws<ArgumentException>(() => Reply.Created("", 1));
        Assert.Throws<ArgumentNullException>(() => Reply.Problem(400, null!));
    }

    /// <summary>A test of a handler looks at what it returns, without a server.</summary>
    [Fact]
    public async Task One_says_what_it_is()
    {
        Assert.Equal(s_ada, await Find(1));
        Assert.Equal(Reply.Problem(404, "This user has left."), await Find(2));
        Reply<User> made = Reply.Created("/users/1", s_ada), wrong = Reply.Problem(409, "?");
        Assert.Equal((201, "/users/1", null, s_ada), (made.Status, made.Location, made.Detail, made.Value));
        Assert.Equal((409, null, "?", null), (wrong.Status, wrong.Location, wrong.Detail, wrong.Value));
        Assert.NotEqual(made, Reply.Created("/users/1"));
        Assert.Equal(0, (await Find(1)).Status);
    }

    [Fact]
    public async Task An_exchange_tells_of_problems_too()
    {
        var told = new Logbook();
        Router router = new Router()
            .MapGet("/", static x => x.Response.Problem(409, "This name is taken."))
            .MapGet("/none", static x => x.Response.Problem(200, "?"))
            .MapGet("/twice", static x =>
            {
                x.Response.SendStatus(403);
                x.Response.Problem(409, "?");
            });
        Assert.Equal((409, "", ProblemJson, """{"title":"Conflict","status":409,"detail":"This name is taken."}"""), await AskAsync(router, "/", told: told));
        Assert.Empty(told.Failures);
        Assert.Equal(500, (await AskAsync(router, "/none", told: told)).Status);
        Assert.IsType<ArgumentOutOfRangeException>(Assert.Single(told.Failures).Exception);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(router, "/twice", told: told));
    }

    /// <summary>An exception of ours says to the client what it can do, and one of the application nothing: what it has is for whoever reads it.</summary>
    [Fact]
    public async Task The_reason_of_an_exception_is_not_told()
    {
        Router router = new Router().MapGet("/", static _ => throw new RequestException(409, "secret"));
        Assert.Equal((409, "", "", ""), await AskAsync(router, "/"));
    }
}
