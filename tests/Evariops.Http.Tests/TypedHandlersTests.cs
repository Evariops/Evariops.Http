using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Evariops.Http.Tests;

/// <summary>Handlers that are given what their parameters say, by the code that is generated for them: this project is built with the generator, as one that has the package is.</summary>
public sealed class TypedHandlersTests
{
    public enum Colour
    {
        Red,
        DarkBlue,
    }

    [Flags]
    public enum Days
    {
        None = 0,
        Monday = 1,
        Tuesday = 2,
    }

    /// <summary>One of an application's own, which .NET knows by its interface alone.</summary>
    public readonly record struct Point(int X, int Y) : IParsable<Point>
    {
        static Point IParsable<Point>.Parse(string s, IFormatProvider? provider) => throw new NotSupportedException();

        static bool IParsable<Point>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out Point result)
        {
            string[] parts = s!.Split(',');
            result = default;
            if (parts.Length != 2 || !int.TryParse(parts[0], provider, out int x) || !int.TryParse(parts[1], provider, out int y))
                return false;
            result = new Point(x, y);
            return true;
        }
    }

    private static async Task<(int Status, string Type, string Body)> AskAsync(Router router, string target, string verb = "GET")
    {
        string answer = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(await EngineConnection.AnswerAsync(router, $"{verb} {target} HTTP/1.1\r\nHost: a\r\nContent-Length: 0\r\n\r\n")));
        int end = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal), type = answer.IndexOf("Content-Type: ", StringComparison.Ordinal);
        return (int.Parse(answer.AsSpan(9, 3), CultureInfo.InvariantCulture), type < 0 ? "" : answer[(type + 14)..answer.IndexOf('\r', type)], answer[(end + 4)..]);
    }

    private static async Task AssertAsync(Router router, string target, string body, int status = 200, string verb = "GET")
    {
        (int Status, string Type, string Body) answer = await AskAsync(router, target, verb);
        Assert.Equal((target, status, body), (target, answer.Status, answer.Body));
    }

    /// <summary>The client is told what it has to send.</summary>
    private static async Task AssertRefusedAsync(Router router, string target, string why) =>
        Assert.Equal((target, 400, "application/problem+json", $$"""{"title":"Bad Request","status":400,"detail":"{{why}}"}"""), await AskAsync(router, target) is var (status, type, body) ? (target, status, type, body) : default);

    // ---- What a handler takes ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_handler_takes_the_parameters_of_its_path()
    {
        Router router = new Router()
            .MapGet("/", () => "Hello!")
            .MapGet("/hello/{name}", (string name) => $"Hello, {name}!")
            .MapGet("/users/{id}", (int id) => $"User {id}")
            .MapGet("/users/{id}/posts/{post}", (Guid post, long id) => $"{id} {post:N}")
            .MapGet("/files/{*path}", (string path) => $"[{path}]")
            .MapGet("/bytes/{name}", (ReadOnlySpan<byte> name) => $"{name.Length}")
            .MapGet("/case/{Id}", (byte id) => $"{id}");
        await AssertAsync(router, "/", "Hello!");
        await AssertAsync(router, "/hello/caf%C3%A9%2F1", "Hello, café/1!");
        await AssertAsync(router, "/users/42", "User 42");
        await AssertAsync(router, "/users/-42", "User -42");
        await AssertRefusedAsync(router, "/users/x", "'id', in the path, has to be a whole number from -2147483648 to 2147483647.");
        await AssertRefusedAsync(router, "/users/4294967296", "'id', in the path, has to be a whole number from -2147483648 to 2147483647.");
        await AssertAsync(router, "/users/7/posts/01234567-89ab-cdef-0123-456789abcdef", "7 0123456789abcdef0123456789abcdef");
        await AssertRefusedAsync(router, "/users/7/posts/8", "'post', in the path, has to be a UUID.");
        await AssertAsync(router, "/files/a/b", "[a/b]");
        await AssertAsync(router, "/files/", "[]");
        await AssertAsync(router, "/bytes/%C3%A9", "2");
        await AssertAsync(router, "/case/255", "255");
        await AssertRefusedAsync(router, "/case/256", "'Id', in the path, has to be a whole number from 0 to 255.");
    }

    [Fact]
    public async Task It_takes_the_values_of_the_query()
    {
        Router router = new Router()
            .MapGet("/search", (string q, int page = 1, string? sort = null, int? size = null) => $"{q}|{page}|{sort ?? "none"}|{size?.ToString(CultureInfo.InvariantCulture) ?? "none"}")
            .MapGet("/all", (bool a, DateOnly b, double c, Colour d, Point e, decimal f, char g, Colour h = Colour.DarkBlue, string i = "a\"\\b", double j = 1.5, long k = long.MinValue) =>
                string.Create(CultureInfo.InvariantCulture, $"{a} {b:O} {c} {d} {e.X}/{e.Y} {f} {g} {h} {i} {j} {k}"))
            .MapGet("/days", (Days on) => $"{(int)on}")
            .MapGet("/bytes", (ReadOnlySpan<byte> q) => $"{q.Length}");
        await AssertAsync(router, "/search?q=a", "a|1|none|none");
        await AssertAsync(router, "/search?q=caf%c3%a9+noir&page=2&sort=up&size=10", "café noir|2|up|10");
        await AssertAsync(router, "/search?q=", "|1|none|none");
        await AssertAsync(router, "/search?q", "|1|none|none");
        await AssertRefusedAsync(router, "/search?q=a&q=b", "The query has 'q' more than once.");
        await AssertRefusedAsync(router, "/search?q=a&page=2&page=3", "The query has 'page' more than once.");
        await AssertRefusedAsync(router, "/search?q=a&sort=up&sort=up", "The query has 'sort' more than once.");
        await AssertAsync(router, "/search?q=a&other=1&other=2", "a|1|none|none"); // nobody asks for that one
        await AssertAsync(router, "/search?%71=a&p%61ge=2", "a|2|none|none");
        await AssertAsync(router, "/search?q=100%&page=1", "100%|1|none|none");
        await AssertRefusedAsync(router, "/search", "The query needs 'q'."); // it is missing
        await AssertRefusedAsync(router, "/search?Q=a", "The query needs 'q'."); // that is another
        await AssertRefusedAsync(router, "/search?qq=a&xq=b", "The query needs 'q'.");
        await AssertRefusedAsync(router, "/search?q=a&page=", "'page', in the query, has to be a whole number from -2147483648 to 2147483647."); // it may be missing, and not be wrong
        await AssertRefusedAsync(router, "/search?q=a&size=x", "'size', in the query, has to be a whole number from -2147483648 to 2147483647.");
        await AssertAsync(router, "/all?a=true&b=2026-12-31&c=-1.5e3&d=red&e=3,4&f=0.10&g=%C3%A9", "True 2026-12-31 -1500 Red 3/4 0.10 é DarkBlue a\"\\b 1.5 -9223372036854775808");
        await AssertAsync(router, "/all?a=true&b=2026-12-31&c=1&d=1&e=3,4&f=1&g=x&h=RED&i=&j=2&k=3", "True 2026-12-31 1 DarkBlue 3/4 1 x Red  2 3");
        await AssertRefusedAsync(router, "/all?a=true&b=2026-12-31&c=1&d=7&e=3,4&f=1&g=x", "The query needs 'd': one of Red, DarkBlue."); // no such colour
        await AssertRefusedAsync(router, "/all?a=true&b=2026-12-31&c=1&d=1&e=3&f=1&g=x", "The query needs a valid 'e'.");
        await AssertAsync(router, "/days?on=monday,Tuesday", "3");
        await AssertRefusedAsync(router, "/days", "The query needs 'on': one of None, Monday, Tuesday, or several with commas between them.");
        await AssertAsync(router, "/bytes?q=%C3%A9", "2");
    }

    [Fact]
    public async Task An_array_takes_all_that_the_query_has_of_its_name()
    {
        Router router = new Router()
            .MapGet("/tags", (string[] tag) => $"{tag.Length}: {string.Join('|', tag)}")
            .MapGet("/ids", (int[] id, string? sort) => $"{id.Sum()} {sort}")
            .MapGet("/perhaps", (Guid[]? id) => id is null ? "null" : $"{id.Length}")
            .MapGet("/colours", (Colour[] c, Point[] p) => $"{string.Join('|', c)} {string.Join('|', p.Select(static p => p.X))}")
            .MapPost("/later", async (string[] tag, User user) =>
            {
                await Task.Yield();
                return $"{user.Name} {string.Join('|', tag)}";
            });
        router.MapGroup("/of/{id}").MapGet("/", (int id, int[] other) => $"{id} {other.Length}");
        await AssertAsync(router, "/tags?tag=a&x=1&tag=caf%C3%A9+noir&%74ag=", "3: a|café noir|");
        await AssertAsync(router, "/tags?tag=a,b", "1: a,b"); // a comma is one of the value
        await AssertAsync(router, "/tags", "0: ");
        await AssertAsync(router, "/ids?id=1&id=2&id=39&sort=up", "42 up");
        await AssertRefusedAsync(router, "/ids?id=1&id=x", "Each 'id', in the query, has to be a whole number from -2147483648 to 2147483647.");
        await AssertRefusedAsync(router, "/ids?id=1&id=", "Each 'id', in the query, has to be a whole number from -2147483648 to 2147483647.");
        await AssertAsync(router, "/perhaps", "null");
        await AssertAsync(router, "/perhaps?id=01234567-89ab-cdef-0123-456789abcdef", "1");
        await AssertAsync(router, "/colours?c=red&p=1,2&c=DarkBlue&p=3,4", "Red|DarkBlue 1|3");
        await AssertRefusedAsync(router, "/colours?p=1", "Each 'p', in the query, has to be valid.");
        await AssertAsync(router, "/of/7?other=1&other=2", "7 2");
        Assert.EndsWith("\r\n\r\nAda a|b", await EngineConnection.AnswerAsync(router, "POST /later?tag=a&tag=b HTTP/1.1\r\nHost: a\r\nContent-Type: application/json\r\nContent-Length: 21\r\n\r\n{\"id\":1,\"name\":\"Ada\"}"));
    }

    /// <summary>Each kind of value has words for whoever writes a client, which are not those of .NET. What was sent is not among them.</summary>
    [Fact]
    public async Task A_client_is_told_what_it_has_to_send()
    {
        Router router = new Router()
            .MapGet("/bool", (bool a) => "").MapGet("/char", (char a) => "").MapGet("/double", (double? a) => "").MapGet("/decimal", (decimal a = 1) => "").MapGet("/ulong", (ulong a) => "")
            .MapGet("/date", (DateOnly a) => "").MapGet("/time", (TimeOnly? a) => "").MapGet("/moment", (DateTimeOffset a) => "").MapGet("/colour", (Colour? a) => "")
            .MapGet("/point", (Point? a) => "").MapGet("/status", (System.Net.HttpStatusCode a) => "").MapGet("/RETURN/{RETURN}", (int RETURN) => "");
        await AssertRefusedAsync(router, "/bool?a=x", "The query needs 'a': true or false.");
        await AssertRefusedAsync(router, "/char?a=xy", "The query needs 'a': one character.");
        await AssertRefusedAsync(router, "/double?a=x", "'a', in the query, has to be a number.");
        await AssertRefusedAsync(router, "/decimal?a=x", "'a', in the query, has to be a number.");
        await AssertRefusedAsync(router, "/ulong?a=-1", "The query needs 'a': a whole number from 0 to 18446744073709551615.");
        await AssertRefusedAsync(router, "/date?a=x", "The query needs 'a': a date, as 2026-12-31.");
        await AssertRefusedAsync(router, "/time?a=x", "'a', in the query, has to be a time, as 23:59:59.");
        await AssertRefusedAsync(router, "/moment?a=x", "The query needs 'a': a date and its time, as 2026-12-31T23:59:59Z.");
        await AssertRefusedAsync(router, "/colour?a=x", "'a', in the query, has to be one of Red, DarkBlue.");
        await AssertRefusedAsync(router, "/point?a=x", "'a', in the query, is not valid.");
        await AssertRefusedAsync(router, "/status?a=x", "The query needs a valid 'a'."); // it has too many names
        await AssertRefusedAsync(router, "/RETURN/x", "'RETURN', in the path, has to be a whole number from -2147483648 to 2147483647.");
        foreach (string whole in (string[])["/date?a=2026-12-31", "/time?a=23:59:59", "/moment?a=2026-12-31T23:59:59Z"]) // they are what they are told to be
            await AssertAsync(router, whole, "");
    }

    /// <summary>The culture of the machine is not that of a request.</summary>
    [Fact]
    public async Task Numbers_are_written_as_they_are_in_no_language()
    {
        Router router = new Router().MapGet("/{n}", (double n) => n > 1 ? "more" : "less");
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("") { NumberFormat = { NumberDecimalSeparator = ",", NumberGroupSeparator = "." } };
            await AssertAsync(router, "/0.5", "less");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public async Task It_may_take_the_exchange_too()
    {
        Router router = new Router()
            .MapPost("/users/{id}", (Exchange exchange, int id) =>
            {
                exchange.Response.Status = 201;
                exchange.Response.AddHeader("location"u8, "/users/1"u8);
                return $"{exchange.Request.Verb} {id}";
            })
            .MapGet("/given", (Exchange exchange, string? name) => exchange.Response.Text($"given {name}"))
            .MapGet("/left", (CancellationToken left) => $"{left.CanBeCanceled} {left.IsCancellationRequested}")
            .MapGet("/gone", (Exchange exchange) => { exchange.Response.Status = 410; })
            .MapGet("/itself", (Exchange exchange) =>
            {
                exchange.Response.SendStatus(403);
                return (string?)null;
            });
        await AssertAsync(router, "/users/7", "Post 7", 201, "POST");
        await AssertAsync(router, "/given?name=a", "given a");
        await AssertAsync(router, "/left", "True False");
        await AssertAsync(router, "/gone", "", 410);
        await AssertAsync(router, "/itself", "", 403);
    }

    /// <summary>The path of a group is not in the call: a parameter of it is found as one of the path is, and goes before one of the query.</summary>
    [Fact]
    public async Task It_takes_those_of_its_group_too()
    {
        var router = new Router();
        IRoutes users = router.MapGroup("/users/{id}");
        users.MapGet("/", (int id) => $"user {id}").MapGet("/posts/{post}", (int id, int post, int page = 1) => $"{id} {post} {page}");
        string path = "/" + "{" + (users is null ? "" : "name") + "}/x"; // which is no constant
        router.MapGet(path, (string name) => name);
        await AssertAsync(router, "/users/7", "user 7");
        await AssertAsync(router, "/users/7?id=8", "user 7");
        await AssertRefusedAsync(router, "/users/x?id=8", "The request needs 'id': a whole number from -2147483648 to 2147483647.");
        await AssertAsync(router, "/users/7/posts/8?page=2", "7 8 2");
        await AssertAsync(router, "/some/x?name=other", "some");
    }

    // ---- What it gives ----------------------------------------------------------------------------------------

    [Fact]
    public async Task What_it_returns_is_the_response()
    {
        const string Text = "text/plain; charset=utf-8", Json = "application/json", Bytes = "application/octet-stream";
        Router router = new Router()
            .MapGet("/text", () => "é")
            .MapGet("/utf8", () => "é"u8)
            .MapGet("/none", () => (string?)null)
            .MapGet("/bytes", () => new byte[] { 65, 66 })
            .MapGet("/memory", () => new ReadOnlyMemory<byte>([67, 68]))
            .MapGet("/number", () => long.MinValue)
            .MapGet("/small", () => (byte)7)
            .MapGet("/perhaps", (bool isThere) => isThere ? 5 : (int?)null)
            .MapGet("/true", () => true)
            .MapGet("/nothing", () => { })
            .MapDelete("/nothing", () => { });
        Assert.Equal((200, Text, "é"), await AskAsync(router, "/text"));
        Assert.Equal((200, Text, "é"), await AskAsync(router, "/utf8"));
        Assert.Equal((404, "", ""), await AskAsync(router, "/none"));
        Assert.Equal((200, Bytes, "AB"), await AskAsync(router, "/bytes"));
        Assert.Equal((200, Bytes, "CD"), await AskAsync(router, "/memory"));
        Assert.Equal((200, Json, "-9223372036854775808"), await AskAsync(router, "/number"));
        Assert.Equal((200, Json, "7"), await AskAsync(router, "/small"));
        Assert.Equal((200, Json, "5"), await AskAsync(router, "/perhaps?isThere=true"));
        Assert.Equal((404, "", ""), await AskAsync(router, "/perhaps?isThere=false"));
        Assert.Equal((200, Json, "true"), await AskAsync(router, "/true"));
        Assert.Equal((204, "", ""), await AskAsync(router, "/nothing"));
        Assert.Equal((204, "", ""), await AskAsync(router, "/nothing", "DELETE"));
    }

    private static string Sure(string? text) => text!;

    private static string? Perhaps(string? text) => text;

    /// <summary>One that the code says may be there is that nothing was found. Any other is a mistake of the application: a 404 would hide it from everybody.</summary>
    [Fact]
    public async Task A_null_is_a_404_when_it_is_meant_and_a_failure_when_it_is_not()
    {
        var told = new Logbook();
        Router router = new Router()
            .MapGet("/meant", (string? text) => text)
            .MapGet("/meant/method", Perhaps)
            .MapGet("/meant/later", async (string? text) => { await Task.Yield(); return text; })
            .MapGet("/meant/list", IEnumerable<Spot>? () => null)
            .MapGet("/meant/one", (string? text) => text is null ? null : new User(1, text))
            .MapGet("/mistake", (string? text) => text!)
            .MapGet("/mistake/method", Sure)
            .MapGet("/mistake/later", async (string? text) => { await Task.Yield(); return Sure(text); })
            .MapGet("/mistake/list", () => (Spot[])null!)
            .MapGet("/mistake/one", (string? text) => text is null ? (User)null! : new User(1, text))
            .MapGet("/mistake/answered", (Exchange exchange) =>
            {
                exchange.Response.SendStatus(403);
                return Sure(null);
            });
        foreach (string path in (string[])["", "/method", "/later", "/list", "/one"])
        {
            Assert.Equal((path, 404, 0), (path, await StatusAsync("/meant" + path), told.Failures.Length));
            Assert.Equal((path, 500, 1), (path, await StatusAsync("/mistake" + path), told.Failures.Length));
            Assert.Contains("returned null", Assert.IsType<InvalidOperationException>(told.Failures[0].Exception).Message);
            Assert.Equal("/mistake" + path, told.Failures[0].Of["Path"]);
            told.Clear();
        }

        Assert.Equal(200, await StatusAsync("/mistake?text=a"));
        Assert.Equal(403, await StatusAsync("/mistake/answered"));
        Assert.Empty(told.Failures);

        async Task<int> StatusAsync(string target)
        {
            var connection = new EngineConnection(router);
            connection.Clock.Observer = new Hosting.Observer(new HttpServerOptions { Logger = told }, isTls: false);
            await connection.SendAsync($"GET {target} HTTP/1.1\r\nHost: a\r\n\r\n");
            return int.Parse((await connection.EndAsync()).AsSpan(9, 3), CultureInfo.InvariantCulture);
        }
    }

    [Fact]
    public async Task What_it_waits_for_is_waited_for()
    {
        Router router = new Router()
            .MapGet("/task/{id}", async (int id) =>
            {
                await Task.Delay(20);
                return $"task {id}";
            })
            .MapGet("/value/{id}", async ValueTask<int?> (int id) =>
            {
                await Task.Yield();
                return id == 0 ? null : id;
            })
            .MapGet("/nothing", async (Exchange exchange) =>
            {
                await Task.Yield();
                exchange.Response.Status = 202;
            })
            .MapGet("/method/{id}", Later)
            .MapGet("/fails", async Task<string> (int id = 0) =>
            {
                await Task.Yield();
                throw new InvalidOperationException("on purpose");
            });
        await AssertAsync(router, "/task/7", "task 7");
        await AssertRefusedAsync(router, "/task/x", "'id', in the path, has to be a whole number from -2147483648 to 2147483647.");
        await AssertAsync(router, "/value/7", "7");
        await AssertAsync(router, "/value/0", "", 404);
        await AssertAsync(router, "/nothing", "", 202);
        await AssertAsync(router, "/method/7?times=2", "7 7 ");
        await AssertAsync(router, "/fails", "", 500);
    }

    private static async Task<string> Later(int id, int times = 1)
    {
        await Task.Yield();
        return string.Concat(Enumerable.Repeat($"{id} ", times));
    }

    private string _state = "of an instance";

    private string State(int id) => $"{_state} {id}";

    internal delegate string Show(int id, string name);

    /// <summary>However the handler is written, and the route added.</summary>
    [Fact]
    public async Task A_handler_may_be_a_method_or_a_delegate()
    {
        static string Local(int id) => $"local {id}";
        Show show = static (id, name) => $"{name} {id}";
        Func<string> plain = static () => "plain";
        int count = 0;
        Router router = new Router().MapGet("/state/{id}", State).MapGet("/local/{id}", Local).MapGet("/show/{id}", show).MapGet("/plain", plain)
            .MapGet("/captured", () => $"{++count}")
            .Map(Verb.Options, "/options/{id}", (int id) => $"options {id}")
            .MapGet(handler: (int id) => $"named {id}", path: "/named/{id}")
            .MapPut("/put/{id}", (int id) => $"put {id}").MapPatch("/patch/{id}", (int id) => $"patch {id}").MapDelete("/delete/{id}", (int id) => $"delete {id}");
        Routes.MapGet(router, "/static/{id}", (int id) => $"static {id}");
        await AssertAsync(router, "/state/1", "of an instance 1");
        _state = "changed";
        await AssertAsync(router, "/state/1", "changed 1");
        await AssertAsync(router, "/local/2", "local 2");
        await AssertAsync(router, "/show/3?name=a", "a 3");
        await AssertAsync(router, "/plain", "plain");
        await AssertAsync(router, "/captured", "1");
        await AssertAsync(router, "/captured", "2");
        await AssertAsync(router, "/options/4", "options 4", verb: "OPTIONS");
        await AssertAsync(router, "/named/5", "named 5");
        await AssertAsync(router, "/put/6", "put 6", verb: "PUT");
        await AssertAsync(router, "/patch/7", "patch 7", verb: "PATCH");
        await AssertAsync(router, "/delete/8", "delete 8", verb: "DELETE");
        await AssertAsync(router, "/static/9", "static 9");
    }

    [Fact]
    public async Task A_server_takes_them_as_a_router_does()
    {
        await using HttpServer app = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").Build();
        app.MapGet("/users/{id}", (int id) => $"user {id}");
        app.Start();
        using var client = new HttpClient();
        Assert.Equal("user 7", await client.GetStringAsync(new Uri($"http://{app.Addresses[0]}/users/7"), TestContext.Current.CancellationToken));
    }

    /// <summary>A call that no code was generated for, for it is not written as one, says so.</summary>
    [Fact]
    public void Without_the_generator_it_is_refused()
    {
        Func<Router, string, Delegate, Router> map = Routes.MapGet;
        Assert.Contains("'/a'", Assert.Throws<NotSupportedException>(() => map(new Router(), "/a", () => "a")).Message);
    }

    // ---- From a header, or a cookie ---------------------------------------------------------------------------

    private static async Task<(int Status, string Body)> AskWithAsync(Router router, string fields, string verb = "GET", string body = "")
    {
        string answer = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(await EngineConnection.AnswerAsync(router, $"{verb} / HTTP/1.1\r\nHost: a\r\n{fields}Content-Length: {body.Length}\r\n\r\n{body}")));
        return (int.Parse(answer.AsSpan(9, 3), CultureInfo.InvariantCulture), answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
    }

    private static string Problem(string why) => $$"""{"title":"Bad Request","status":400,"detail":"{{why}}"}""";

    [Fact]
    public async Task A_handler_takes_the_headers_that_it_names()
    {
        Router router = new Router().MapGet("/", ([FromHeader("x-api-key")] string key, [FromHeader("X-Version")] int version, [FromHeader] Colour? colour, [FromHeader("x-raw")] ReadOnlySpan<byte> raw, [FromHeader("x-most")] int most = 7) =>
            $"{key} {version} {colour} {raw.Length} {most}");
        Assert.Equal((200, "k 2 Red 3 7"), await AskWithAsync(router, "X-Api-Key: k\r\nx-version: 2\r\nColour: red\r\nX-Raw: abc\r\n"));
        Assert.Equal((200, "k 2  0 9"), await AskWithAsync(router, "X-Api-Key: k\r\nx-version: 2\r\nx-raw:\r\nx-most: 9\r\n"));
        Assert.Equal((400, Problem("The request needs the header 'x-api-key'.")), await AskWithAsync(router, "x-version: 2\r\nx-raw: a\r\n"));
        Assert.Equal((400, Problem("The request needs the header 'X-Version': a whole number from -2147483648 to 2147483647.")), await AskWithAsync(router, "x-api-key: k\r\nx-version: two\r\nx-raw: a\r\n"));
        Assert.Equal((400, Problem("The header 'colour' has to be one of Red, DarkBlue.")), await AskWithAsync(router, "x-api-key: k\r\nx-version: 2\r\nx-raw: a\r\ncolour: green\r\n"));
        Assert.Equal((400, Problem("The header 'x-most' has to be a whole number from -2147483648 to 2147483647.")), await AskWithAsync(router, "x-api-key: k\r\nx-version: 2\r\nx-raw: a\r\nx-most: all\r\n"));
    }

    [Fact]
    public async Task A_handler_takes_the_cookies_that_it_names()
    {
        Router router = new Router().MapGet("/", ([FromCookie("session")] string? session, [FromCookie] Guid? id) => $"{session ?? "nobody"} {id:N}");
        Assert.Equal((200, "nobody "), await AskWithAsync(router, ""));
        Assert.Equal((200, "é 0123456789abcdef0123456789abcdef"), await AskWithAsync(router, "Cookie: a=b; id=01234567-89ab-cdef-0123-456789abcdef; session=%C3%A9\r\n"));
        Assert.Equal((400, Problem("The cookie 'id' has to be a UUID.")), await AskWithAsync(router, "Cookie: id=1\r\n"));
        router = new Router().MapGet("/", ([FromCookie("session")] string session, [FromCookie] Point at) => session + at.X);
        Assert.Equal((200, "s1"), await AskWithAsync(router, "Cookie: session=s; at=1%2C2\r\n"));
        Assert.Equal((400, Problem("The request needs the cookie 'session'.")), await AskWithAsync(router, "Cookie: at=1%2C2\r\n"));
        Assert.Equal((400, Problem("The request needs a valid cookie 'at'.")), await AskWithAsync(router, "Cookie: session=s; at=1\r\n"));
    }

    /// <summary>Beside a body, which is waited for, and a parameter of the path that has the same name.</summary>
    [Fact]
    public async Task They_go_with_whatever_else_it_takes()
    {
        Router router = new Router()
            .MapPost("/", async (User user, [FromHeader("x-tag")] string tag, [FromCookie] string? session) => { await Task.Yield(); return $"{user.Name} {tag} {session}"; })
            .MapGet("/{id}", (int id, [FromHeader("id")] int other) => $"{id} {other}");
        Assert.Equal((200, "Ada t s"), await AskWithAsync(router, "Content-Type: application/json\r\nX-Tag: t\r\nCookie: session=s\r\n", "POST", """{"id":1,"name":"Ada"}"""));
        Assert.Equal((400, Problem("The request needs the header 'x-tag'.")), await AskWithAsync(router, "Content-Type: application/json\r\n", "POST", """{"id":1,"name":"Ada"}"""));
        Assert.EndsWith("\r\n\r\n1 2", await EngineConnection.AnswerAsync(router, "GET /1 HTTP/1.1\r\nHost: a\r\nId: 2\r\n\r\n"));
    }
}
