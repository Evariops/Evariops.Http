using System.Text;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>Cookies, both ways, over each version of HTTP: browsers cut theirs into several fields over the last two.</summary>
public sealed class CookieTests
{
    // ---- Those of a client --------------------------------------------------------------------------------------

    /// <summary>Asks <c>/?name</c> with cookies in as many fields as are given, and gets the body.</summary>
    private static async Task<string> AskAsync(Router router, int version, string query, params string[] cookies)
    {
        if (version == 1)
        {
            string answer = await EngineConnection.AnswerAsync(router, $"GET /{query} HTTP/1.1\r\nHost: a\r\n{string.Concat(cookies.Select(static c => $"Cookie: {c}\r\n"))}X-Last: 1\r\n\r\n");
            return answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        }

        if (version == 2)
        {
            var connection = new EngineConnection(router, isHttp2: true);
            await connection.SendAsync([.. Preface, .. Frame(Headers, EndStream | EndHeaders, 1, [0x82, 0x86, .. Literal(":path", "/" + query), .. Literal(":authority", "a"), .. cookies.SelectMany(static c => Literal("cookie", c)), .. Literal("x-last", "1")])]);
            return Encoding.Latin1.GetString([.. Read(connection.TakeAnswer()).Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]);
        }

        byte[] head = Http3Client.Block([.. Http3Client.Request("GET", "/" + query), .. cookies.Select(static c => Http3Client.Literal("cookie", c)), Http3Client.Literal("x-last", "1")]);
        return Encoding.Latin1.GetString(Http3Client.BodyOf(await (await new QuicInMemory(router).AskAsync(head)).AnswerAsync()));
    }

    private static readonly Router s_tells = new Router().MapGet("/", static x =>
    {
        x.Request.TryGetQuery("name"u8, out ReadOnlySpan<byte> name);
        x.Response.Text(x.Request.TryGetCookie(name, out ReadOnlySpan<byte> value) ? $"[{Encoding.Latin1.GetString(value)}]" : "none");
    });

    [Theory]
    [InlineData("a", "[1]")]
    [InlineData("session", "[x=y==]")] // only the first equals sign ends a name
    [InlineData("last", "[]")]
    [InlineData("sessio", "none")]
    [InlineData("A", "none")] // their case counts
    [InlineData("1", "none")] // a value is no name
    [InlineData("alone", "none")]
    public async Task One_is_found_by_its_name(string name, string told)
    {
        const string All = "a=1; session=x=y==;b=2 ;  alone; a=3; last=";
        foreach (int version in (int[])[1, 2, 3])
            Assert.Equal((version, told), (version, await AskAsync(s_tells, version, "?name=" + name, All)));
        foreach (int version in (int[])[2, 3])
            Assert.Equal((version, told), (version, await AskAsync(s_tells, version, "?name=" + name, "a=1", "session=x=y==", "b=2; alone", "a=3", "last=")));
    }

    [Fact]
    public async Task Without_cookies_there_is_none()
    {
        foreach (int version in (int[])[1, 2, 3])
            Assert.Equal((version, "none"), (version, await AskAsync(s_tells, version, "?name=a")));
    }

    /// <summary>However many fields a client has made of them, they are one to who reads that field, in the place of the first.</summary>
    [Fact]
    public async Task Their_field_is_whole_for_who_reads_it()
    {
        Router router = new Router().MapGet("/", static x =>
        {
            var text = new StringBuilder();
            for (int turn = 0; turn < 2; turn++) // it stays the same
            {
                for (int i = 0; i < x.Request.HeaderCount; i++)
                {
                    x.Request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
                    if (name.SequenceEqual("cookie"u8) || name.SequenceEqual("x-last"u8))
                        text.Append(Encoding.Latin1.GetString(name)).Append('=').Append(Encoding.Latin1.GetString(value)).Append('|');
                }
            }

            x.Request.TryGetHeader("cookie"u8, out ReadOnlySpan<byte> whole);
            x.Request.TryGetCookie("c"u8, out ReadOnlySpan<byte> one);
            x.Response.Text($"{text}{Encoding.Latin1.GetString(whole)}|{Encoding.Latin1.GetString(one)}");
        });
        const string Told = "cookie=a=1; b=2; c=3|x-last=1|cookie=a=1; b=2; c=3|x-last=1|a=1; b=2; c=3|3";
        Assert.Equal(Told, await AskAsync(router, 2, "", "a=1", "b=2", "c=3"));
        Assert.Equal(Told, await AskAsync(router, 3, "", "a=1", "b=2", "c=3"));
        Assert.Equal(Told, await AskAsync(router, 2, "", "a=1; b=2; c=3"));
    }

    /// <summary>What one request had is not there for the next, on the same connection and with the same memory.</summary>
    [Fact]
    public async Task Those_of_a_request_are_its_own()
    {
        var connection = new EngineConnection(s_tells, isHttp2: true);
        await connection.SendAsync(Preface);
        connection.TakeAnswer();
        for (int stream = 1; stream < 9; stream += 2)
        {
            bool hasSome = stream % 4 == 1;
            await connection.SendAsync(Frame(Headers, EndStream | EndHeaders, stream, [0x82, 0x86, .. Literal(":path", "/?name=b"), .. Literal(":authority", "a"), .. hasSome ? [.. Literal("cookie", "a=1"), .. Literal("cookie", "b=" + stream)] : Array.Empty<byte>()]));
            Assert.Equal(hasSome ? $"[{stream}]" : "none", Encoding.Latin1.GetString([.. Read(connection.TakeAnswer()).Where(static f => f.Type == Data).SelectMany(static f => f.Payload)]));
        }
    }

    /// <summary>Each piece is a field: as many are refused as of any others.</summary>
    [Fact]
    public async Task They_count_among_the_fields()
    {
        var connection = new EngineConnection(s_tells, isHttp2: true);
        await connection.SendAsync([.. Preface, .. Frame(Headers, EndStream | EndHeaders, 1, [0x82, 0x86, 0x84, .. Literal(":authority", "a"), .. Enumerable.Range(0, 101).SelectMany(static i => Literal("cookie", $"c{i}={i}"))])]);
        Assert.Contains("431", Encoding.Latin1.GetString(Read(connection.TakeAnswer()).First(static f => f.Stream == 1).Payload));
        Assert.Equal("[99]", await AskAsync(s_tells, 2, "?name=c99", [.. Enumerable.Range(1, 99).Select(static i => $"c{i}={i}")]));
    }

    // ---- Those of the server --------------------------------------------------------------------------------------

    private static async Task<string[]> SetByAsync(Action<HttpResponse> handler) =>
        [.. (await EngineConnection.AnswerAsync(new Router().MapGet("/", x => handler(x.Response)), "GET / HTTP/1.1\r\nHost: a\r\n\r\n")).Split("\r\n").Where(static l => l.StartsWith("set-cookie: ", StringComparison.Ordinal)).Select(static l => l["set-cookie: ".Length..])];

    [Fact]
    public async Task One_is_as_closed_as_a_session_wants_it() =>
        Assert.Equal(["session=abc; path=/; secure; httponly; samesite=lax"], await SetByAsync(static x => x.AddCookie("session", "abc")));

    [Fact]
    public async Task What_its_options_say_is_told()
    {
        var kept = new CookieOptions { MaxAge = TimeSpan.FromDays(30), Path = "/app", Domain = "example.com", SameSite = SameSiteMode.Strict };
        Assert.Equal(
        [
            "a=1; max-age=2592000; path=/app; domain=example.com; secure; httponly; samesite=strict",
            "b=2; max-age=2592000; path=/app; domain=example.com; secure; httponly; samesite=strict", // they may serve again
            "c=3; path=/; samesite=lax",
            "d=4; path=/; secure; httponly; samesite=none",
            "a=; max-age=0; path=/app; domain=example.com; secure; httponly; samesite=strict",
            "session=; max-age=0; path=/; secure; httponly; samesite=lax",
        ], await SetByAsync(x =>
        {
            x.AddCookie("a", "1", kept);
            x.AddCookie("b", "2", kept);
            x.AddCookie("c", "3", new() { Secure = false, HttpOnly = false });
            x.AddCookie("d", "4", new() { SameSite = SameSiteMode.None });
            x.DeleteCookie("a", kept);
            x.DeleteCookie("session");
        }));
    }

    /// <summary>Any text goes and comes back, and none of it ends the cookie or the field.</summary>
    [Theory]
    [InlineData("été 100%, \"a\"; b=c\\d", "%C3%A9t%C3%A9%20100%25%2C%20%22a%22%3B%20b=c%5Cd")]
    [InlineData("a\r\nset-cookie: b=c", "a%0D%0Aset-cookie:%20b=c")]
    [InlineData("eyJhbGciOiJ.e30-_~+/==", "eyJhbGciOiJ.e30-_~+/==")] // what tokens are made of stays as it is
    [InlineData("", "")]
    public async Task Any_text_comes_back_as_it_was(string value, string written)
    {
        string set = Assert.Single(await SetByAsync(x => x.AddCookie("a", value, new() { Secure = false, HttpOnly = false })));
        Assert.Equal($"a={written}; path=/; samesite=lax", set);
        Router router = new Router().MapGet("/", x => x.Response.Text(x.Request.TryGetCookie("a"u8, out ReadOnlySpan<byte> read) && Encoding.UTF8.GetString(read) == value ? "same" : "other"));
        Assert.Equal("same", await AskAsync(router, 1, "", set.Split("; ")[0]));
    }

    /// <summary>Of somebody else, who writes no escapes.</summary>
    [Fact]
    public async Task A_percent_sign_that_is_no_escape_is_one() => Assert.Equal("[100%]", await AskAsync(s_tells, 1, "?name=a", "a=100%"));

    [Theory]
    [InlineData("a b", "c", null)]
    [InlineData("a=b", "c", null)]
    [InlineData("", "c", null)]
    [InlineData("é", "c", null)]
    [InlineData("a\r\nb", "c", null)]
    [InlineData("__Host-a", "c", "/app")]
    [InlineData("__host-a", "c", "/app")]
    public async Task One_that_no_browser_takes_is_refused(string name, string value, string? path) => Assert.Empty(await SetByAsync(x =>
    {
        CookieOptions? options = path is null ? null : new() { Path = path };
        Assert.Throws<ArgumentException>(() => x.AddCookie(name, value, options));
        Assert.Throws<ArgumentException>(() => x.DeleteCookie(name, options));
    }));

    [Fact]
    public async Task Nor_is_one_too_long_or_open_to_all_in_clear() => Assert.Empty(await SetByAsync(static x =>
    {
        Assert.Throws<ArgumentException>(() => x.AddCookie("a", new string('b', 4096)));
        Assert.Throws<ArgumentException>(() => x.AddCookie("__Secure-a", "b", new() { Secure = false }));
        Assert.Throws<ArgumentException>(() => x.AddCookie("a", "b", new() { SameSite = SameSiteMode.None, Secure = false }));
        foreach (string wrong in (string[])["", "app", "/a;b", "/é", "/a\r\n"])
            Assert.Throws<ArgumentException>(() => new CookieOptions { Path = wrong });
        foreach (string wrong in (string[])["", "a b", "a;b", "é.fr", "a\r\n"])
            Assert.Throws<ArgumentException>(() => new CookieOptions { Domain = wrong });
    }));

    [Fact]
    public async Task The_longest_is_taken() => Assert.Single(await SetByAsync(static x => x.AddCookie("a", new string('b', 4095))));
}
