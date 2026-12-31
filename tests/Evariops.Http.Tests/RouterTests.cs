using System.Text;
using Evariops.Http.Routing;

namespace Evariops.Http.Tests;

/// <summary>Which route serves a path, and what it takes from it.</summary>
public sealed class RouterTests
{
    private static async Task<(int Status, string Body)> AskAsync(Router router, string path, string verb = "GET")
    {
        string answer = await EngineConnection.AnswerAsync(router, $"{verb} {path} HTTP/1.1\r\nHost: a\r\nContent-Length: 0\r\n\r\n");
        return (int.Parse(answer.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
    }

    /// <summary>Tells the route, and what it has of each of its parameters.</summary>
    private static Action<Exchange> Tell(string route) => exchange =>
    {
        var text = new StringBuilder(route);
        foreach (string piece in route.Split('{').Skip(1))
        {
            string name = piece[..piece.IndexOf('}')].TrimStart('*');
            Assert.True(exchange.Request.TryGetParameter(Encoding.UTF8.GetBytes(name), out ReadOnlySpan<byte> value));
            text.Append('|').Append(Encoding.UTF8.GetString(value));
        }

        exchange.Response.Text(text.ToString());
    };

    private static Router Of(params IEnumerable<string> routes)
    {
        var router = new Router();
        foreach (string route in routes)
            router.MapGet(route, Tell(route));
        return router;
    }

    // ---- Parameters -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("/users/{id}", "/users/42", "42")]
    [InlineData("/users/{id}", "/users/a.b,c;d=e", "a.b,c;d=e")]
    [InlineData("/{a}", "/x", "x")]
    [InlineData("/{a}/{b}/{c}", "/x/y/z", "x|y|z")]
    [InlineData("/{a}/{b}/{c}/{d}/{e}/{f}/{g}/{h}", "/1/2/3/4/5/6/7/8", "1|2|3|4|5|6|7|8")]
    [InlineData("/users/{id}/posts/{post}", "/users/42/posts/7", "42|7")]
    [InlineData("/users/{id}/", "/users/42/", "42")]
    [InlineData("/café/{thé}", "/caf%c3%a9/x", "x")]
    [InlineData("/a b/{x}", "/a%20b/x", "x")]
    // What is left of the path, which may be nothing
    [InlineData("/files/{*path}", "/files/a/b/c", "a/b/c")]
    [InlineData("/files/{**path}", "/files/a/b/c", "a/b/c")]
    [InlineData("/files/{*path}", "/files/", "")]
    [InlineData("/files/{*path}", "/files//a/", "/a/")]
    [InlineData("/{*path}", "/", "")]
    [InlineData("/{*path}", "/a/b", "a/b")]
    [InlineData("/{site}/{*path}", "/x/a/b", "x|a/b")]
    // Without its escapes, once: a slash that was escaped is one of the name
    [InlineData("/users/{id}", "/users/caf%C3%A9%20%2525", "café %25")]
    [InlineData("/users/{id}", "/users/a%2Fb", "a/b")]
    [InlineData("/users/{id}", "/users/..%2F..%2Fetc", "../../etc")]
    [InlineData("/files/{*path}", "/files/a%2Fb/c", "a/b/c")]
    // Dots are followed first
    [InlineData("/users/{id}", "/users/a/../b", "b")]
    public async Task A_route_takes_its_parameters(string route, string path, string values) =>
        Assert.Equal((200, $"{route}|{values}"), await AskUtf8Async(route, path));

    private static async Task<(int, string)> AskUtf8Async(string route, string path)
    {
        (int status, string body) = await AskAsync(Of(route), path);
        return (status, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(body)));
    }

    [Theory]
    [InlineData("/users/{id}", "/users")]
    [InlineData("/users/{id}", "/users/")] // a parameter is something
    [InlineData("/users/{id}", "/users/42/")]
    [InlineData("/users/{id}", "/users/42/posts")]
    [InlineData("/users/{id}", "/Users/42")]
    [InlineData("/users/{id}", "/users//42")]
    [InlineData("/users/{id}/posts", "/users//posts")]
    [InlineData("/users/{id}/posts/{post}", "/users/42/posts/")]
    [InlineData("/{a}/{b}/{c}/{d}/{e}/{f}/{g}/{h}", "/1/2/3/4/5/6/7/8/9")]
    [InlineData("/{a}/{b}/{c}/{d}/{e}/{f}/{g}/{h}", "/1/2/3/4/5/6/7")]
    [InlineData("/files/{*path}", "/files")]
    [InlineData("/files/{*path}", "/file/a")]
    [InlineData("/files/", "/files/a")] // a slash at the end is one, and means nothing else
    [InlineData("/files/", "/files")]
    [InlineData("/files", "/files/")]
    [InlineData("/a/{x}", "/a%2Fb")]
    public async Task Another_path_is_not_of_it(string route, string path) => Assert.Equal((404, ""), await AskAsync(Of(route), path));

    [Fact]
    public async Task A_parameter_may_be_a_number_or_the_like()
    {
        Router router = new Router()
            .MapGet("/number/{n}", static x =>
            {
                if (x.Request.TryGetParameter("n"u8, out int n))
                    x.Response.Text($"{n}");
                else
                    x.Response.SendStatus(400);
            })
            .MapGet("/id/{id}", static x => x.Response.Text($"{x.Request.TryGetParameter("id"u8, out Guid id)} {id:N}"))
            .MapGet("/none/{id}", static x => x.Response.Text($"{x.Request.TryGetParameter("ID"u8, out ReadOnlySpan<byte> _)} {x.Request.TryGetParameter("other"u8, out int _)}"))
            .MapGet("/exact", static x => x.Response.Text($"{x.Request.TryGetParameter("id"u8, out ReadOnlySpan<byte> _)}"));
        Assert.Equal((200, "-42"), await AskAsync(router, "/number/-42"));
        Assert.Equal((200, "42"), await AskAsync(router, "/number/%34%32"));
        Assert.Equal((400, ""), await AskAsync(router, "/number/4x"));
        Assert.Equal((400, ""), await AskAsync(router, "/number/99999999999"));
        Assert.Equal((200, "True 0123456789abcdef0123456789abcdef"), await AskAsync(router, "/id/01234567-89ab-cdef-0123-456789abcdef"));
        Assert.Equal((200, "False False"), await AskAsync(router, "/none/1"));
        Assert.Equal((200, "False"), await AskAsync(router, "/exact"));
    }

    /// <summary>They are those of the request, and not of the one before on its connection.</summary>
    [Fact]
    public async Task A_request_has_no_parameter_of_another()
    {
        Router router = new Router()
            .MapGet("/users/{id}", static x => x.Response.Text($"[{(x.Request.TryGetParameter("id"u8, out ReadOnlySpan<byte> id) ? Encoding.UTF8.GetString(id) : "none")}|{Encoding.UTF8.GetString(x.Request.Rest)}]"))
            .MapGet("/exact", static x => x.Response.Text($"[{(x.Request.TryGetParameter("id"u8, out ReadOnlySpan<byte> _) ? "some" : "none")}|{Encoding.UTF8.GetString(x.Request.Rest)}]"));
        string answer = await EngineConnection.AnswerAsync(router, string.Concat(((string[])["/users/one", "/exact", "/users/2", "/exact"]).Select(static p => $"GET {p} HTTP/1.1\r\nHost: a\r\n\r\n")));
        Assert.Equal(["[one|]", "[none|]", "[2|]", "[none|]"], answer.Split('[').Skip(1).Select(static p => "[" + p[..(p.IndexOf(']') + 1)]));
    }

    // ---- Which one -------------------------------------------------------------------------------------------

    /// <summary>The most precise, from the first segment on, in whatever order they were added.</summary>
    [Theory]
    [InlineData("/users/me", "/users/me")]
    [InlineData("/users/42", "/users/{id}|42")]
    [InlineData("/users/me/posts", "/users/{id}/posts|me")] // the more precise beginning leads nowhere
    [InlineData("/users/42/posts", "/users/{id}/posts|42")]
    [InlineData("/users/42/posts/7", "/users/{*path}|42/posts/7")]
    [InlineData("/users/42/photos", "/users/{*path}|42/photos")]
    [InlineData("/users/", "/users/{*path}|")]
    [InlineData("/users", "/{a}|users")]
    [InlineData("/other/me", "/{a}/me|other")]
    [InlineData("/other/you", "/{*all}|other/you")]
    [InlineData("/", "/{*all}|")]
    [InlineData("/a/b/c/x", "/a/b/{x}/{y}|c|x")]
    [InlineData("/a/z/c/x", "/a/{x}/c/{y}|z|x")]
    [InlineData("/a/b/c/d", "/a/b/c/d")]
    public async Task The_most_precise_route_serves(string path, string expected)
    {
        string[] routes = ["/users/me", "/users/{id}", "/users/{id}/posts", "/users/{*path}", "/{a}", "/{a}/me", "/{*all}", "/a/b/{x}/{y}", "/a/{x}/c/{y}", "/a/b/c/d"];
        Assert.Equal((200, expected), await AskAsync(Of(routes), path));
        Assert.Equal((200, expected), await AskAsync(Of(routes.Reverse()), path));
    }

    /// <summary>Beside a search that tries each route in turn: random routes, of few names so that they are close to each other.</summary>
    [Fact]
    public async Task It_is_the_one_that_trying_them_all_finds()
    {
        var random = new Random(9110);
        string[] names = ["a", "b", "a", "b", "abcdefgh", "abcdefghi", "", "%2F", "{x}", "{y}"];
        for (int turn = 0; turn < 300; turn++)
        {
            string[] routes = [.. Enumerable.Range(0, random.Next(1, 25)).Select(_ =>
            {
                string[] segments = [.. Enumerable.Range(0, random.Next(1, 5)).Select(i => names[random.Next(names.Length)] switch { ['{', ..] => $"{{p{i}}}", var name => name })];
                return "/" + string.Join('/', segments) + (random.Next(5) == 0 ? "/{*rest}" : "");
            }).Distinct()]; // the names of parameters are those of their places: the same path is the same text
            Router router = Of(routes);
            for (int i = 0; i < 40; i++)
            {
                string path = "/" + string.Join('/', Enumerable.Range(0, random.Next(1, 6)).Select(_ => names[random.Next(8)]));
                string? expected = routes.Where(r => Serves(r, path)).MinBy(static r => string.Concat(r[1..].Split('/').Select(static s => s.StartsWith("{*", StringComparison.Ordinal) ? '3' : s.StartsWith('{') ? '2' : '1')) + '0', StringComparer.Ordinal);
                (int status, string body) = await AskAsync(router, path);
                Assert.True((expected is null ? 404 : 200, expected ?? "") == (status, body.Split('|')[0]), $"{path} of {string.Join(' ', routes)}: {body}, and not {expected}");
            }
        }

        static bool Serves(string route, string path)
        {
            string[] of = route[1..].Split('/'), segments = path[1..].Split('/');
            for (int i = 0; i < of.Length; i++)
            {
                if (of[i].StartsWith("{*", StringComparison.Ordinal))
                    return i < segments.Length;
                if (i >= segments.Length || (of[i].StartsWith('{') ? segments[i].Length == 0 : of[i] != segments[i]))
                    return false;
            }

            return of.Length == segments.Length;
        }
    }

    /// <summary>Many, and of names that look like each other.</summary>
    [Fact]
    public async Task Any_number_of_routes_are_told_apart()
    {
        string[] paths = [.. Enumerable.Range(0, 500).SelectMany(static i => (string[])[$"/api/v1/resource-{i}/list", $"/r{i}", $"/api/{i}/{{id}}/x", $"/{new string('a', i % 40)}{i}"])];
        Router router = Of(paths);
        foreach (string path in paths)
            Assert.Equal((200, path + (path.Contains('{') ? "|7" : "")), await AskAsync(router, path.Replace("{id}", "7", StringComparison.Ordinal)));
        Assert.Equal(404, (await AskAsync(router, "/api/v1/resource-500/list")).Status);
    }

    // ---- Methods ---------------------------------------------------------------------------------------------

    /// <summary>One that is less precise serves the methods that the other has not; and a client that asks by none of them is told them all.</summary>
    [Fact]
    public async Task A_method_goes_to_the_route_that_has_it()
    {
        Router router = new Router()
            .MapPut("/users/me", Tell("/users/me"))
            .MapGet("/users/{id}", Tell("/users/{id}"))
            .MapDelete("/users/{*path}", Tell("/users/{*path}"))
            .MapPost("/users/{id}/posts", Tell("/users/{id}/posts"));
        Assert.Equal((200, "/users/me"), await AskAsync(router, "/users/me", "PUT"));
        Assert.Equal((200, "/users/{id}|me"), await AskAsync(router, "/users/me"));
        Assert.Equal((200, "/users/{*path}|me"), await AskAsync(router, "/users/me", "DELETE"));
        Assert.Equal((200, "/users/{*path}|1/posts"), await AskAsync(router, "/users/1/posts", "DELETE"));
        Assert.Contains("\r\nallow: GET, HEAD, PUT, DELETE\r\n", await EngineConnection.AnswerAsync(router, "PATCH /users/me HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.Contains("\r\nallow: POST, DELETE\r\n", await EngineConnection.AnswerAsync(router, "GET /users/1/posts HTTP/1.1\r\nHost: a\r\n\r\n"));
        Assert.Equal((405, ""), await AskAsync(router, "/users/me", "OPTIONS"));
        Assert.Equal((501, ""), await AskAsync(router, "/users/me", "QUERY"));
        Assert.Equal((404, ""), await AskAsync(router, "/groups/me", "PUT"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HEAD_is_served_by_GET_unless_it_has_a_route(bool isFirst)
    {
        var router = new Router();
        if (isFirst)
            router.Map(Verb.Head, "/{x}", static x => x.Response.SendStatus(202));
        router.MapGet("/{x}", static x => x.Response.Text("got"u8)).MapGet("/{x}/y", static x => x.Response.Text("got"u8));
        if (!isFirst)
            router.Map(Verb.Head, "/{x}", static x => x.Response.SendStatus(202));
        Assert.Equal((202, ""), await AskAsync(router, "/a", "HEAD"));
        Assert.Equal((200, ""), await AskAsync(router, "/a/y", "HEAD"));
        Assert.Equal((200, "got"), await AskAsync(router, "/a"));
    }

    // ---- What is no route ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("users/{id}")]
    [InlineData("/users/{}")]
    [InlineData("/users/{*}")]
    [InlineData("/users/{id")]
    [InlineData("/users/id}")]
    [InlineData("/users/{id}.json")]
    [InlineData("/users/x{id}")]
    [InlineData("/users/{a}{b}")]
    [InlineData("/users/{id:int}")]
    [InlineData("/users/{id?}")]
    [InlineData("/users/{id=1}")]
    [InlineData("/users/{a/b}")]
    [InlineData("/{*path}/x")]
    [InlineData("/{a}/x/{a}")]
    [InlineData("/{a}/../b")]
    [InlineData("/{a}/%zz")]
    [InlineData("/{a}?b")]
    [InlineData("/{a}/{b}/{c}/{d}/{e}/{f}/{g}/{h}/{i}")]
    public void A_path_that_no_request_would_have_is_refused(string path) => Assert.Throws<ArgumentException>(() => new Router().MapGet(path, static x => x.Response.SendStatus(204)));

    [Theory]
    [InlineData("/a", "/a")]
    [InlineData("/a b", "/a%20b")]
    [InlineData("/%61", "/a")]
    [InlineData("/users/{id}", "/users/{name}")]
    [InlineData("/{a}/{*b}", "/{c}/{*d}")]
    public void Two_routes_are_not_of_the_same_paths(string first, string second)
    {
        Router router = new Router().MapGet(first, static x => x.Response.SendStatus(204)).MapPost(second, static x => x.Response.SendStatus(204));
        Assert.Contains($"by {first}.", Assert.Throws<ArgumentException>(() => router.MapGet(second, static x => x.Response.SendStatus(204))).Message);
    }

    /// <summary>Requests look for their routes on any thread, and wait for nobody: one that is added meanwhile would be found, or not, or break what they read.</summary>
    [Fact]
    public async Task A_route_that_comes_once_requests_are_served_is_refused()
    {
        Router router = new Router().MapGet("/", static x => x.Response.Text("root"u8));
        Assert.Equal((404, ""), await AskAsync(router, "/late"));
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => router.MapGet("/late", static x => x.Response.Text("late"u8)));
        Assert.Contains("'/late' comes too late", refused.Message);
        Assert.Equal((404, ""), await AskAsync(router, "/late"));

        await using var app = new HttpServer();
        using HttpClient client = app.CreateClient();
        app.MapGet("/", static x => x.Response.Text("root"u8)); // nobody has asked yet
        Assert.Equal("root", await client.GetStringAsync("/", TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => app.MapGroup("/api").MapGet("/late", static x => x.Response.Text("late"u8)));
    }

    // ---- Groups ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_group_has_the_beginning_of_its_paths()
    {
        var router = new Router();
        IRoutes api = router.MapGroup("/api/");
        api.MapGet("/", static x => x.Response.Text("api"u8)).MapGet("/time", static x => x.Response.Text("time"u8));
        api.MapGroup("/users/{id}").MapGet("", Tell("{id}")).MapGet("/posts/{post}", Tell("{id}{post}"));
        router.MapGroup("/").MapGet("/", static x => x.Response.Text("root"u8));
        Assert.Equal((200, "api"), await AskAsync(router, "/api"));
        Assert.Equal((404, ""), await AskAsync(router, "/api/"));
        Assert.Equal((200, "time"), await AskAsync(router, "/api/time"));
        Assert.Equal((200, "{id}|7"), await AskAsync(router, "/api/users/7"));
        Assert.Equal((200, "{id}{post}|7|8"), await AskAsync(router, "/api/users/7/posts/8"));
        Assert.Equal((200, "root"), await AskAsync(router, "/"));
        Assert.Throws<ArgumentException>(() => router.MapGroup("api"));
        Assert.Throws<ArgumentException>(() => api.MapGet("time", static x => x.Response.SendStatus(204)));
    }

    [Fact]
    public void What_is_named_is_found_and_nothing_else()
    {
        var table = new NameTable<string>();
        string[] names = [.. Enumerable.Range(0, 60).SelectMany(static n => (string[])[new string('x', n), new string('x', n) + "y", "y" + new string('x', n)]).Distinct()];
        foreach (string name in names)
        {
            Assert.Null(table.Find(Encoding.ASCII.GetBytes(name)));
            table.Add(Encoding.ASCII.GetBytes(name), name);
        }

        Assert.All(names, name => Assert.Same(name, table.Find(Encoding.ASCII.GetBytes(name))));
        Assert.Null(table.Find("z"u8));
    }
}
