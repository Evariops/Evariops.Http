using System.Text;
using Evariops.Http.Protocol;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http3.Http3Client;
using FrameClient = Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Conformance;

/// <summary>RFC 3986, 6.2.2: paths that mean the same are one, whatever the version of HTTP. A rule about a path would be of no use if another way to write it went around.</summary>
public sealed class Paths
{
    private static ValueTask Tell(Exchange exchange)
    {
        exchange.Respond("text/plain"u8, [.. exchange.Request.Path, .. "|"u8, .. exchange.Request.Rest, .. "|"u8, .. exchange.Request.Query, .. "|"u8, .. exchange.Request.Target]);
        return default;
    }

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", Tell).Map(Verb.Get, "/a", Tell).Map(Verb.Get, "/a/{*rest}", Tell).Map(Verb.Get, "/a/g/{*rest}", Tell).Map(Verb.Get, "/été/{*rest}", Tell)
        .Map(Verb.Get, "/a b", Tell).Map(Verb.Get, "/%3a%62", Tell).Map(Verb.Get, "/.well-known/{*rest}", Tell);

    public enum Version
    {
        Http1,
        Http2,
        Http3,
    }

    /// <summary>The status, and what the handler tells.</summary>
    private static async Task<(int Status, string Text)> AskAsync(Version version, string target)
    {
        if (version == Version.Http1)
        {
            string answer = await EngineConnection.AnswerAsync(s_router, $"GET {target} HTTP/1.1\r\nHost: a\r\nX: y\r\n\r\n");
            return (int.Parse(answer.AsSpan(9, 3), System.Globalization.CultureInfo.InvariantCulture), answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]);
        }

        if (version == Version.Http2)
        {
            var connection = new EngineConnection(s_router, isHttp2: true);
            await connection.SendAsync([.. FrameClient.Preface, .. FrameClient.Frame(FrameClient.Headers, FrameClient.EndStream | FrameClient.EndHeaders, 1, [0x82, 0x86, .. FrameClient.Literal(":path", target), .. FrameClient.Literal("x", "y")])]);
            (byte Type, byte Flags, int Stream, byte[] Payload)[] got = [.. FrameClient.Read(connection.TakeAnswer()).Where(static f => f.Stream == 1)];
            int status = got[0].Payload is [0x88, ..] ? 200 : int.Parse(got[0].Payload.AsSpan(2, 3), System.Globalization.CultureInfo.InvariantCulture); // a name of the table, and three digits
            return (status, Encoding.Latin1.GetString([.. got.Where(static f => f.Type == FrameClient.Data).SelectMany(static f => f.Payload)]));
        }

        var third = new QuicInMemory(s_router);
        List<(long Type, byte[] Payload)> frames = await (await third.AskAsync(Block(Request("GET", target)))).AnswerAsync();
        return (StatusOf(frames[0].Payload), Encoding.Latin1.GetString(BodyOf(frames)));
    }

    public static MatrixTheoryData<Version, (string Target, string Path, string Left)> Right => new(
        Enum.GetValues<Version>(),
        [
            ("/", "/", ""),
            ("/a", "/a", ""),
            // 6.2.2.2: letters, digits and -._~ need no escape
            ("/%61", "/a", ""),
            ("/%61/%7Euser%2D%2e%5f%30", "/a/~user-._0", "~user-._0"),
            // 6.2.2.1: the others keep theirs, in upper case
            ("/a/%3a%2fb%c3%a9%25%00", "/a/%3A%2Fb%C3%A9%25%00", "%3A%2Fb%C3%A9%25%00"),
            ("/a/%2561", "/a/%2561", "%2561"), // it is unescaped once
            ("/a/b:c;d=e,f@!$&'()*+", "/a/b:c;d=e,f@!$&'()*+", "b:c;d=e,f@!$&'()*+"),
            // 6.2.2.3 and 5.2.4: dots, escaped or not
            ("/./a/b", "/a/b", "b"),
            ("/a/./b", "/a/b", "b"),
            ("/a/b/.", "/a/b/", "b/"),
            ("/a/b/..", "/a/", ""),
            ("/a/b/../", "/a/", ""),
            ("/b/../a/c", "/a/c", "c"),
            ("/b/%2e%2E/a/c", "/a/c", "c"),
            ("/b/.%2e/a/c", "/a/c", "c"),
            ("/a/b/c/./../../g", "/a/g", "g"),
            ("/../../a/b", "/a/b", "b"),
            ("/a/..", "/", ""),
            ("/..", "/", ""),
            ("/.", "/", ""),
            ("/a/g/../../a/g/x", "/a/g/x", "x"),
            ("/a/b//../c", "/a/b/c", "b/c"),
            // which are no such segments
            ("/a/...", "/a/...", "..."),
            ("/a/..b/.c/d../e.", "/a/..b/.c/d../e.", "..b/.c/d../e."),
            ("/a/..%2Fb", "/a/..%2Fb", "..%2Fb"),
            ("/a/..;x/b", "/a/..;x/b", "..;x/b"),
            ("/.well-known/x", "/.well-known/x", "x"),
            // 6.2.2: an empty segment is one
            ("/a//b", "/a//b", "/b"),
            // a route as it is read, and one that is escaped more than it has to be
            ("/%C3%A9t%c3%a9/b", "/%C3%A9t%C3%A9/b", "b"),
            ("/a%20b", "/a%20b", ""),
            ("/%3Ab", "/%3Ab", ""),
        ]);

    [Theory]
    [MemberData(nameof(Right))]
    public async Task A_path_is_the_same_however_it_is_written(Version version, (string Target, string Path, string Left) of)
    {
        foreach (string query in (string[])["", "?", "?x=/../%61%zz&y=?"]) // which is no path, and stays as it is
            Assert.Equal((200, $"{of.Path}|{of.Left}|{(query.Length > 1 ? query[1..] : "")}|{of.Target}{query}"), await AskAsync(version, of.Target + query));
    }

    /// <summary>2.1: a percent sign has two digits behind it. And a slash that is escaped is none.</summary>
    [Theory]
    [ByEachVersion("/a/%", 400)]
    [ByEachVersion("/a/%6", 400)]
    [ByEachVersion("/a/%6g", 400)]
    [ByEachVersion("/a/%g1/../b", 400)]
    [ByEachVersion("/%zz?a=b", 400)]
    [ByEachVersion("//a", 404)]
    [ByEachVersion("/A", 404)]
    [ByEachVersion("/a%2Fb", 404)]
    [ByEachVersion("/%2Fa", 404)]
    [ByEachVersion("/a/../../b", 404)]
    [ByEachVersion("/:b", 404)] // 2.2: this sign may mean something, and is not the same as its escape
    public async Task Another_is_not(Version version, string target, int status) => Assert.Equal((status, ""), await AskAsync(version, target));

    /// <summary>Those of a request for a whole URI too (RFC 9112, 3.2.2), and of one that has no path.</summary>
    [Theory]
    [InlineData("http://b/x/../a/%62?q", "/a/b|b|q|/x/../a/%62?q")]
    [InlineData("http://b/.?q", "/||q|/.?q")]
    [InlineData("http://b?/../q", "/||/../q|/?/../q")]
    public async Task A_whole_URI_has_a_path_too(string target, string expected) => Assert.Equal((200, expected), await AskAsync(Version.Http1, target));

    /// <summary>As long as a target may be, and nothing but what has to be written otherwise.</summary>
    [Theory]
    [InlineData(Version.Http1)]
    [InlineData(Version.Http2)]
    [InlineData(Version.Http3)]
    public async Task A_long_path_is_followed_to_its_end(Version version)
    {
        string target = "/a/" + string.Concat(Enumerable.Repeat("%62/../", version == Version.Http2 ? 17 : 1000)) + "c"; // that client writes lengths of one byte
        Assert.Equal((200, $"/a/c|c||{target}"), await AskAsync(version, target));
    }

    /// <summary>Beside the algorithm as RFC 3986 writes it, word for word; and what is normal stays as it is.</summary>
    [Fact]
    public void Any_path_becomes_what_the_RFC_says()
    {
        string[] pieces = ["/", "/", "/", ".", ".", "%2e", "%2E", "a", "%61", "%2f", "%C3", "..", "b.c"];
        var random = new Random(3986);
        for (int i = 0; i < 200_000; i++)
        {
            string path = "/" + string.Concat(Enumerable.Range(0, random.Next(12)).Select(_ => pieces[random.Next(pieces.Length)]));
            byte[] text = Encoding.ASCII.GetBytes(path), into = new byte[text.Length];
            Assert.True(UriText.TryNormalize(text, into, out int length));
            string normal = Encoding.ASCII.GetString(into, 0, length);
            string expected = RemoveDotSegments(path.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase).Replace("%61", "a", StringComparison.Ordinal).Replace("%2f", "%2F", StringComparison.Ordinal));
            Assert.True(expected == normal, $"{path}: {normal}, and not {expected}");
            if (!UriText.MayNotBeNormal(text))
                Assert.Equal(path, normal);
            Assert.True(UriText.TryNormalize(into.AsSpan(0, length).ToArray(), into, out int again) && again == length && Encoding.ASCII.GetString(into, 0, again) == normal);
        }
    }

    /// <summary>RFC 3986, 5.2.4, by its letters.</summary>
    private static string RemoveDotSegments(string input)
    {
        string output = "";
        while (input.Length > 0)
        {
            if (input.StartsWith("../", StringComparison.Ordinal)) // A
            {
                input = input[3..];
            }
            else if (input.StartsWith("./", StringComparison.Ordinal))
            {
                input = input[2..];
            }
            else if (input.StartsWith("/./", StringComparison.Ordinal)) // B
            {
                input = input[2..];
            }
            else if (input == "/.")
            {
                input = "/";
            }
            else if (input.StartsWith("/../", StringComparison.Ordinal) || input == "/..") // C
            {
                input = "/" + (input.Length > 4 ? input[4..] : "");
                output = output[..Math.Max(output.LastIndexOf('/'), 0)];
            }
            else if (input is "." or "..") // D
            {
                input = "";
            }
            else // E
            {
                int end = input.IndexOf('/', 1);
                output += end < 0 ? input : input[..end];
                input = end < 0 ? "" : input[end..];
            }
        }

        return output;
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("/a?b")]
    [InlineData("/%g")]
    [InlineData("http://a/")]
    public void What_is_no_path_is_no_route(string path) => Assert.Throws<ArgumentException>(() => new Router().Map(Verb.Get, path, Tell));
}

/// <summary>A path by each version, and its status.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class ByEachVersionAttribute(string target, int status) : Xunit.v3.DataAttribute
{
    public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(System.Reflection.MethodInfo testMethod, Xunit.Sdk.DisposalTracker disposalTracker) =>
        new([.. Enum.GetValues<Paths.Version>().Select(v => new TheoryDataRow(v, target, status))]);

    public override bool SupportsDiscoveryEnumeration() => true;
}
