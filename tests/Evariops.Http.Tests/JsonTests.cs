using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Http.Json;
using Evariops.Http.Tests.Http2;

namespace Evariops.Http.Tests;

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record User(int Id, string Name)
{
    public User? Friend { get; init; }
}

[SimdJsonSerializable]
public readonly partial record struct Spot(int X, int Y);

[SimdJsonSerializable]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed partial class Strict
{
    [JsonPropertyName("the_id")]
    public required byte Id { get; init; }

    public DateOnly Day { get; init; }

    public Strict? Inner { get; init; }
}

/// <summary>Bodies of JSON, both ways: by the exchange, and by handlers that take and return the types of an application.</summary>
public sealed class JsonTests
{
    private static async Task<(int Status, string Type, string Body)> AskAsync(Router router, string verb, string path, string? body = null, string? type = "application/json", int pieces = 1)
    {
        var connection = new EngineConnection(router);
        byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
        await connection.SendAsync($"{verb} {path} HTTP/1.1\r\nHost: a\r\n{(type is null || body is null ? "" : $"Content-Type: {type}\r\n")}{(body is null ? "" : $"Content-Length: {bytes.Length}\r\n")}\r\n");
        foreach (byte[] piece in bytes.Chunk(Math.Max(1, bytes.Length / pieces)))
            await connection.SendAsync(piece);
        string answer = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(await connection.EndAsync()));
        int end = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal), at = answer.IndexOf("Content-Type: ", StringComparison.Ordinal);
        return (int.Parse(answer.AsSpan(9, 3), CultureInfo.InvariantCulture), at < 0 ? "" : answer[(at + 14)..answer.IndexOf('\r', at)], answer[(end + 4)..]);
    }

    private static (int, string, string) Refused(int status, string why) => (status, "application/problem+json", $$"""{"title":"{{status switch { 400 => "Bad Request", 413 => "Content Too Large", _ => "Unsupported Media Type" }}}","status":{{status}},"detail":"{{why}}"}""");

    private const string NotJson = "The body has to be JSON in UTF-8, and to say so by its Content-Type: application/json.", NoBody = "The body is missing, or null.";

    private const string Json = "application/json", Ada = """{"id":1,"name":"Ada","friend":null}""";

    // ---- By the exchange --------------------------------------------------------------------------------------

    [Fact]
    public async Task An_exchange_gives_values()
    {
        var ada = new User(1, "Ada");
        Router router = new Router()
            .MapGet("/one", x => x.Response.Json(ada))
            .MapGet("/two", x => x.Response.Json(new User(2, "é\"\n") { Friend = ada }))
            .MapGet("/value", static x => x.Response.Json(new Spot(3, -4)))
            .MapGet("/none", static x => x.Response.Json((User?)null))
            .MapGet("/array", x => x.Response.Json([ada, ada]))
            .MapGet("/list", x => x.Response.Json(new List<User> { ada }))
            .MapGet("/sequence", x => x.Response.Json(Enumerable.Range(1, 3).Select(static i => new Spot(i, i))))
            .MapGet("/empty", static x => x.Response.Json(Array.Empty<User>()))
            .MapGet("/created", x =>
            {
                x.Response.Status = 201;
                x.Response.Json(ada);
            });
        Assert.Equal((200, Json, Ada), await AskAsync(router, "GET", "/one"));
        Assert.Equal((200, Json, """{"id":2,"name":"é\"\n","friend":""" + Ada + "}"), await AskAsync(router, "GET", "/two"));
        Assert.Equal((200, Json, """{"X":3,"Y":-4}"""), await AskAsync(router, "GET", "/value"));
        Assert.Equal((200, Json, "null"), await AskAsync(router, "GET", "/none"));
        Assert.Equal((200, Json, $"[{Ada},{Ada}]"), await AskAsync(router, "GET", "/array"));
        Assert.Equal((200, Json, $"[{Ada}]"), await AskAsync(router, "GET", "/list"));
        Assert.Equal((200, Json, """[{"X":1,"Y":1},{"X":2,"Y":2},{"X":3,"Y":3}]"""), await AskAsync(router, "GET", "/sequence"));
        Assert.Equal((200, Json, "[]"), await AskAsync(router, "GET", "/empty"));
        Assert.Equal((201, Json, Ada), await AskAsync(router, "GET", "/created"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1000)]
    public async Task It_reads_them(int pieces)
    {
        Router router = new Router()
            .MapPost("/one", static async x => x.Response.Text((await x.Request.ReadJsonAsync<User>())?.ToString() ?? "none"))
            .MapPost("/value", static async x => x.Response.Text($"{await x.Request.ReadJsonAsync<Spot>()}"))
            .MapPost("/array", static async x => x.Response.Text($"{(await x.Request.ReadJsonArrayAsync<Spot>())?.Length.ToString(CultureInfo.InvariantCulture) ?? "none"}"))
            .MapPost("/little", static async x => x.Response.Text($"{await x.Request.ReadJsonAsync<Spot>(20)}"));
        string name = string.Concat(Enumerable.Repeat("é😀\\n", 2000));
        Assert.Equal((200, new User(7, name.Replace("\\n", "\n", StringComparison.Ordinal)).ToString()), Told(await AskAsync(router, "POST", "/one", $$"""{ "name": "{{name}}", "id": 7 }""", pieces: pieces)));
        Assert.Equal((200, "Spot { X = 1, Y = 2 }"), Told(await AskAsync(router, "POST", "/value", """{"X":1,"Y":2}""", pieces: pieces)));
        Assert.Equal((200, "300"), Told(await AskAsync(router, "POST", "/array", "[" + string.Join(',', Enumerable.Repeat("""{"X":1,"Y":2}""", 300)) + "]", pieces: pieces)));
        Assert.Equal((200, "none"), Told(await AskAsync(router, "POST", "/one", "null", pieces: pieces)));
        Assert.Equal((200, "none"), Told(await AskAsync(router, "POST", "/array", "null", pieces: pieces)));
        Assert.Equal((200, "none"), Told(await AskAsync(router, "POST", "/one", "", type: null)));
        Assert.Equal((200, "none"), Told(await AskAsync(router, "POST", "/one")));
        Assert.Equal(Refused(400, "The body is no valid JSON: The input contains no JSON value."), await AskAsync(router, "POST", "/value", ""));
        Assert.Equal(Refused(400, "The body has a value of another kind than it should, at $.id"), await AskAsync(router, "POST", "/one", """{"id":"x"}""", pieces: pieces));
        Assert.Equal(Refused(400, "The body is no valid JSON: A string is not closed."), await AskAsync(router, "POST", "/one", """{"id":1,"name":"a\u00""", pieces: pieces));
        Assert.Equal(Refused(400, "The body has a value of another kind than it should, at $"), await AskAsync(router, "POST", "/one", "[]", pieces: pieces));
        Assert.Equal(Refused(400, "The body has a value of another kind than it should, at $"), await AskAsync(router, "POST", "/array", "{}", pieces: pieces));
        Assert.Equal((200, "Spot { X = 1, Y = 2 }"), Told(await AskAsync(router, "POST", "/little", """{"X":1,"Y":2}""".PadRight(20), pieces: pieces)));
        Assert.Equal(Refused(413, "The body may have 20 bytes at the most."), await AskAsync(router, "POST", "/little", """{"X":1,"Y":2}""".PadRight(21)));

        static (int, string) Told((int Status, string Type, string Body) answer) => (answer.Status, answer.Body);
    }

    /// <summary>A page of another site has a browser send a form or a text without a question. That it is JSON, it has to say.</summary>
    [Theory]
    [InlineData("application/json", true)]
    [InlineData("Application/JSON", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("application/json;charset=\"UTF-8\"; q=1", true)]
    [InlineData("application/problem+json", true)]
    [InlineData("application/vnd.api+json; profile=\"a\"", true)]
    [InlineData("application/json; charset=utf-16", false)]
    [InlineData("application/json; a=b; charset=iso-8859-1", false)]
    [InlineData("application/jsonp", false)]
    [InlineData("application/+json", false)]
    [InlineData("text/plain", false)]
    [InlineData("text/plain; application/json", false)]
    [InlineData("application/x-www-form-urlencoded", false)]
    [InlineData("", false)]
    public async Task A_body_says_that_it_is_JSON(string type, bool isJson)
    {
        Assert.Equal(isJson, JsonBodies.IsJson(Encoding.ASCII.GetBytes(type)));
        Router router = new Router().MapPost("/", static async x => x.Response.Text($"{await x.Request.ReadJsonAsync<Spot>()}"));
        Assert.Equal(isJson ? 200 : 415, (await AskAsync(router, "POST", "/", """{"X":1,"Y":2}""", type)).Status);
        Assert.Equal(415, (await AskAsync(router, "POST", "/", """{"X":1,"Y":2}""", type: null)).Status);
    }

    // ---- By handlers ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Handlers_take_and_return_them()
    {
        Router router = new Router()
            .MapGet("/users/{id}", (int id) => id == 1 ? new User(1, "Ada") : null)
            .MapGet("/spots/{id}", (int id) => id == 1 ? new Spot(1, 2) : (Spot?)null)
            .MapGet("/spot", () => new Spot(5, 6))
            .MapGet("/all", () => new[] { new Spot(1, 2) })
            .MapGet("/list", async () =>
            {
                await Task.Yield();
                return new List<Spot> { new(1, 2) };
            })
            .MapGet("/sequence", IEnumerable<Spot>? (bool isThere = true) => isThere ? Enumerable.Repeat(new Spot(1, 2), 2) : null)
            .MapPost("/users", (User user) => user with { Id = user.Id + 1 })
            .MapPost("/perhaps", (User? user) => user?.Name ?? "nobody")
            .MapPost("/spots", (Spot spot) => spot.X + spot.Y)
            .MapPost("/many", (Spot[] spots) => spots.Length)
            .MapPut("/users/{id}", async (Exchange exchange, int id, User user, bool isNew = false, CancellationToken left = default) =>
            {
                await Task.Yield();
                exchange.Response.Status = isNew && left.CanBeCanceled ? 201 : 200;
                return user with { Id = id };
            })
            .MapDelete("/bytes/{name}", (ReadOnlySpan<byte> name, User user) => $"{name.Length} {user.Name}");
        Assert.Equal((200, Json, Ada), await AskAsync(router, "GET", "/users/1"));
        Assert.Equal((404, "", ""), await AskAsync(router, "GET", "/users/2"));
        Assert.Equal((200, Json, """{"X":1,"Y":2}"""), await AskAsync(router, "GET", "/spots/1"));
        Assert.Equal((404, "", ""), await AskAsync(router, "GET", "/spots/2"));
        Assert.Equal((200, Json, """{"X":5,"Y":6}"""), await AskAsync(router, "GET", "/spot"));
        Assert.Equal((200, Json, """[{"X":1,"Y":2}]"""), await AskAsync(router, "GET", "/all"));
        Assert.Equal((200, Json, """[{"X":1,"Y":2}]"""), await AskAsync(router, "GET", "/list"));
        Assert.Equal((200, Json, """[{"X":1,"Y":2},{"X":1,"Y":2}]"""), await AskAsync(router, "GET", "/sequence"));
        Assert.Equal((404, "", ""), await AskAsync(router, "GET", "/sequence?isThere=false"));
        Assert.Equal((200, Json, """{"id":2,"name":"Ada","friend":null}"""), await AskAsync(router, "POST", "/users", Ada));
        Assert.Equal(Refused(400, NoBody), await AskAsync(router, "POST", "/users", "null"));
        Assert.Equal(Refused(400, "The body is no valid JSON: The document ends inside an array or object."), await AskAsync(router, "POST", "/users", "{"));
        Assert.Equal(Refused(400, NoBody), await AskAsync(router, "POST", "/users"));
        Assert.Equal(Refused(415, NotJson), await AskAsync(router, "POST", "/users", Ada, "text/plain"));
        Assert.Equal("nobody", (await AskAsync(router, "POST", "/perhaps")).Body);
        Assert.Equal("Ada", (await AskAsync(router, "POST", "/perhaps", Ada)).Body);
        Assert.Equal((200, Json, "3"), await AskAsync(router, "POST", "/spots", """{"X":1,"Y":2}"""));
        Assert.Equal((200, Json, "2"), await AskAsync(router, "POST", "/many", """[{"X":1,"Y":2},{"X":1,"Y":2}]"""));
        Assert.Equal(Refused(400, "The body has a value of another kind than it should, at $"), await AskAsync(router, "POST", "/many", """{"X":1,"Y":2}"""));
        Assert.Equal((201, Json, """{"id":9,"name":"Ada","friend":null}"""), await AskAsync(router, "PUT", "/users/9?isNew=true", Ada));
        Assert.Equal(Refused(400, "'id', in the path, has to be a whole number from -2147483648 to 2147483647."), await AskAsync(router, "PUT", "/users/x", Ada));
        Assert.Equal((200, "text/plain; charset=utf-8", "2 Ada"), await AskAsync(router, "DELETE", "/bytes/%C3%A9", Ada));
        Assert.StartsWith("HTTP/1.1 413 ", await EngineConnection.AnswerAsync(router, $"POST /users HTTP/1.1\r\nHost: a\r\nContent-Type: {Json}\r\nContent-Length: 30000001\r\n\r\n{{"));
    }

    /// <summary>What is wrong, and where, by the names of JSON. The types of the application are its own.</summary>
    [Theory]
    [InlineData("""{"Day":"2026-12-31"}""", "The required property 'the_id' is missing. Path: $.")]
    [InlineData("""{"the_id":1,"Inner":{"the_id":"x"}}""", "The body has a value of another kind than it should, at $.Inner.the_id")]
    [InlineData("""{"the_id":256}""", "The body has a number that is too large or too precise, at $.the_id")]
    [InlineData("""{"the_id":1.5}""", "The body has a number that is too large or too precise, at $.the_id")]
    [InlineData("""{"the_id":1,"Day":"today"}""", "The body has a value that is not valid, at $.Day")]
    [InlineData("""{"the_id":1,"more":2}""", "The body has a property that it should not, at $.more")]
    [InlineData("""{"the_id":01}""", "The body is no valid JSON: Invalid number.")]
    [InlineData("""{"the_id":1}{}""", "The body is no valid JSON: Unexpected content after the root value.")]
    public async Task What_does_not_read_is_explained(string body, string why)
    {
        Router router = new Router().MapPost("/", (Strict body) => $"{body.Id}");
        Assert.Equal(Refused(400, why), await AskAsync(router, "POST", "/", body));
        Assert.DoesNotContain(nameof(Strict), why, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_too_deep_is_explained()
    {
        Router router = new Router().MapPost("/", static async x => x.Response.Text($"{await x.Request.ReadJsonAsync<User>()}"));
        Assert.Equal(Refused(400, "The body has too many values within one another."), await AskAsync(router, "POST", "/", new string('[', 5000) + new string(']', 5000)));
    }

    /// <summary>A client that sends another type is told which it may (RFC 9110, 15.5.16).</summary>
    [Fact]
    public async Task What_is_no_JSON_is_told_what_may_be_sent()
    {
        Router router = new Router().MapPost("/", (User user) => user.Name);
        string answer = await EngineConnection.AnswerAsync(router, "POST / HTTP/1.1\r\nHost: a\r\nContent-Type: text/plain\r\nContent-Length: 1\r\n\r\na");
        Assert.StartsWith("HTTP/1.1 415 ", answer);
        Assert.Contains("\r\naccept: application/json\r\n", answer, StringComparison.Ordinal);
    }

    /// <summary>
    /// However long it is, and however long the one before was: a small one is written to memory that is at hand and copied from there, and a large one to memory that leaves with it, whichever version sends it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_of_any_length_comes_whole(bool isHttp2)
    {
        Router router = new Router()
            .MapGet("/one", static x => x.Response.Json(new User(1, new string('é', LengthOf(x)))))
            .MapGet("/array", static x => x.Response.Json<Spot>([.. Enumerable.Range(0, LengthOf(x)).Select(static i => new Spot(i, -i))]))
            .MapGet("/several", static x => x.Response.Json(Enumerable.Range(0, LengthOf(x)).Select(static i => new Spot(i, -i))))
            .MapGet("/list", static x => x.Response.Json(Enumerable.Range(0, LengthOf(x)).Select(static i => new Spot(i, -i)).ToList()));
        foreach (int length in (int[])[1, 5_000, 1, 300, 60_000, 60_000, 2, 3_000, 3_000, 0, 60_000])
        {
            string spots = "[" + string.Join(',', Enumerable.Range(0, length).Select(static i => $$"""{"X":{{i}},"Y":{{-i}}}""")) + "]";
            Assert.Equal($$"""{"id":1,"name":"{{new string('é', length)}}","friend":null}""", await GetAsync("/one", length));
            foreach (string path in (string[])["/array", "/several", "/list"])
                Assert.Equal(spots, await GetAsync(path, length));
        }

        static int LengthOf(Exchange exchange) => exchange.Request.TryGetHeader("x-length"u8, out ReadOnlySpan<byte> told) ? int.Parse(told, CultureInfo.InvariantCulture) : 0;

        async Task<string> GetAsync(string path, int length)
        {
            string told = length.ToString(CultureInfo.InvariantCulture);
            var connection = new EngineConnection(router, isHttp2);
            var all = new List<byte>();
            void TakeAll()
            {
                for (byte[] more = connection.TakeAnswer(); more.Length > 0; more = connection.TakeAnswer()) // the server goes on in here
                    all.AddRange(more);
            }

            if (!isHttp2)
            {
                await connection.SendAsync($"GET {path} HTTP/1.1\r\nHost: a\r\nX-Length: {told}\r\n\r\n");
                TakeAll();
                return Encoding.UTF8.GetString([.. all[(CollectionsMarshal.AsSpan(all).IndexOf("\r\n\r\n"u8) + 4)..]]);
            }

            await connection.SendAsync(FrameClient.Preface);
            await connection.SendAsync(FrameClient.Frame(FrameClient.WindowUpdate, 0, 0, [0x3F, 0, 0, 0]));
            await connection.SendAsync(FrameClient.Frame(FrameClient.Headers, FrameClient.EndStream | FrameClient.EndHeaders, 1, [0x82, 0x86, .. FrameClient.Literal(":path", path), .. FrameClient.Literal(":authority", "a"), .. FrameClient.Literal("x-length", told)]));
            TakeAll();
            if (length > 1000) // else the stream is over
                await connection.SendAsync(FrameClient.Frame(FrameClient.WindowUpdate, 0, 1, [0x3F, 0, 0, 0]));
            TakeAll();
            return Encoding.UTF8.GetString([.. FrameClient.Read([.. all]).Where(static f => f.Type == FrameClient.Data).SelectMany(static f => f.Payload)]);
        }
    }

    /// <summary>A value has code of its own, that may write another response while it is written: neither has a piece of the other.</summary>
    [Fact]
    public async Task One_that_is_written_within_another_does_not_mix_with_it()
    {
        Router router = new Router().MapGet("/", static x => x.Response.Json(Nested()));
        Assert.Equal((200, Json, """[{"X":1,"Y":1},{"X":2,"Y":2}]"""), await AskAsync(router, "GET", "/"));

        static IEnumerable<Spot> Nested()
        {
            yield return new Spot(1, 1);
            Assert.EndsWith("""{"id":1,"name":"inner","friend":null}""", EngineConnection.AnswerAsync(new Router().MapGet("/", static x => x.Response.Json(new User(1, "inner"))), "GET / HTTP/1.1\r\nHost: a\r\n\r\n").GetAwaiter().GetResult());
            yield return new Spot(2, 2);
        }
    }

    [Fact]
    public async Task A_value_that_fails_is_a_handler_that_fails()
    {
        Router router = new Router().MapGet("/", static x => x.Response.Json(Failing())).MapGet("/after", static x => x.Response.Json(new Spot(1, 2)));
        Assert.Equal(500, (await AskAsync(router, "GET", "/")).Status);
        Assert.Equal((200, Json, """{"X":1,"Y":2}"""), await AskAsync(router, "GET", "/after"));

        static IEnumerable<Spot> Failing()
        {
            yield return new Spot(1, 1);
            throw new InvalidOperationException("on purpose");
        }
    }
}
