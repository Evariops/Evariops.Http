using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Tests.Http1;

/// <summary>A head that came whole is read at once, 64 bytes at a time. What that finds is what is found byte after byte, and what a handler sees of it is the same as of a head that came in pieces, which is not read so.</summary>
public sealed class HeadScanTests
{
    private static readonly byte[] s_bytes = [.. Enumerable.Range(0, 256).Select(static i => (byte)i)];

    /// <summary>Each byte at each place, before and behind the end of what is read at once.</summary>
    [Fact]
    public void It_knows_what_ends_a_name_and_a_value()
    {
        var text = new byte[200 + HeadScan.Behind];
        foreach (byte one in s_bytes)
        {
            for (int at = 0; at < 200; at++)
            {
                text.AsSpan(0, 200).Fill((byte)'a');
                (text[at], text[200]) = (one, 0);
                for (int from = 0; from <= at; from += 1 + at / 5)
                {
                    Assert.Equal(Grammar.IsToken([one]) ? 200 : at, new HeadScan(text).EndOfName(from));
                    Assert.Equal(Grammar.IsValue([one]) ? 200 : at, new HeadScan(text).EndOfValue(from));
                }
            }
        }
    }

    /// <summary>One after the other, as the fields of a head are read: what was read for one is not read again for the next.</summary>
    [Fact]
    public void It_goes_on_from_any_place()
    {
        var random = new Random(5);
        for (int i = 0; i < 2_000; i++)
        {
            byte[] text = new byte[300 + HeadScan.Behind];
            for (int at = 0; at < 300; at++)
                text[at] = (byte)(random.Next(12) == 0 ? random.Next(256) : 'a');
            var scan = new HeadScan(text);
            for (int at = 0; at < 300; at += random.Next(40))
            {
                int name = at, value = at;
                while (Grammar.IsToken([text[name]]))
                    name++;
                while (Grammar.IsValue([text[value]]))
                    value++;
                Assert.Equal(name, scan.EndOfName(at));
                Assert.Equal(value, scan.EndOfValue(at));
            }
        }
    }

    [Fact]
    public void It_knows_what_a_target_is()
    {
        var random = new Random(6);
        byte[] often = [.. "/?%. a.#"u8];
        for (int i = 0; i < 20_000; i++)
        {
            byte[] some = [.. Enumerable.Range(0, 64).Select(_ => (byte)(random.Next(30) == 0 ? random.Next(256) : random.Next(4) == 0 ? often[random.Next(random.Next(20) == 0 ? often.Length : 4)] : 'b'))];
            HeadScan.Target(some, out int length, out int path, out bool isNormal);
            int expected = 0;
            while (expected < 64 && Grammar.IsTarget([some[expected]]))
                expected++;
            int question = some.AsSpan(0, expected).IndexOf((byte)'?');
            Assert.Equal((expected, question < 0 ? expected : question), (length, path));
            Assert.Equal(!UriText.MayNotBeNormal(some.AsSpan(0, path)), isNormal);
        }
    }

    [Fact]
    public void It_knows_most_hosts()
    {
        var random = new Random(7);
        byte[] often = [.. "abc-.:0123456789"u8];
        int usual = 0;
        for (int i = 0; i < 100_000; i++)
        {
            byte[] text = [.. Enumerable.Range(0, random.Next(40)).Select(_ => (byte)(random.Next(60) == 0 ? random.Next(256) : often[random.Next(often.Length)]))];
            if (!HeadScan.IsUsualAuthority(text))
                continue;
            usual++;
            Assert.True(Grammar.IsAuthority(text), Encoding.Latin1.GetString(text));
        }

        Assert.True(!HeadScan.IsSupported || usual > 1_000);
        foreach (string host in (string[])["localhost:8080", "127.0.0.1", "www.example.com", "www.example.com:443", "a-long-name.of-a-host.example.com"])
            Assert.Equal(HeadScan.IsSupported && host.Length <= 32, HeadScan.IsUsualAuthority(Encoding.ASCII.GetBytes(host)));
    }

    private static readonly Router s_router = new Router().Map(Verb.Get, "/{*rest}", TellAsync).Map(Verb.Post, "/{*rest}", TellAsync).Map(Verb.Get, "/", TellAsync);

    private static async ValueTask TellAsync(Exchange exchange)
    {
        await exchange.Request.ReadWholeAsync(1000);
        HttpRequest request = exchange.Request;
        var text = new StringBuilder($"{request.Verb}|{Text(request.Path)}|{Text(request.Target)}|{Text(request.Query)}|{Text(request.Authority)}|{Text(request.Body)}");
        for (int i = 0; i < request.HeaderCount; i++)
        {
            request.GetHeader(i, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value);
            text.Append($"|{Text(name)}: {Text(value)}");
        }

        exchange.Response.Send("text/plain"u8, Encoding.Latin1.GetBytes(text.ToString()));
    }

    private static string Text(ReadOnlySpan<byte> bytes) => Encoding.Latin1.GetString(bytes);

    /// <summary>Right ones, and others with a byte changed, added or taken away: what is served of each, and what is told of the others, is the same when its last byte comes alone.</summary>
    [Fact]
    public async Task A_head_says_the_same_in_one_piece_or_in_two()
    {
        var random = new Random(8);
        string[] lines =
        [
            "Host: localhost:8080", "host: a", "HOST:\t example.com \t", "Content-Length: 3", "content-length: 03", "Transfer-Encoding: chunked", "Connection: keep-alive", "Connection: close", "Expect: 100-continue", "Accept: */*",
            "X-Empty:", "X-\u00E9: a", "X-Value: \u00E9", "Cookie: a=b; c=d", $"X-Long: {new string('v', 70)}", $"{new string('n', 65)}: v", "X : a", ": a", " folded", "X: a\tb", "X: a\u007Fb",
        ];
        string[] targets = ["/", "/a?b=c", "/a/../b", "/%41", "/a.b", "/?", "http://a/b", "*", "a", $"/{new string('p', 70)}", "/a#b", "/a b", ""];
        int served = 0;
        for (int i = 0; i < 4_000; i++)
        {
            bool isRight = random.Next(2) == 0;
            string verb = ((string[])["GET", "POST", "PUT", "QUIT", "G T", "get"])[random.Next(isRight ? 2 : 6)];
            var text = new StringBuilder($"{verb} {targets[random.Next(isRight ? 6 : targets.Length)]} {(random.Next(isRight ? 1000 : 10) == 0 ? "HTTP/1.0" : "HTTP/1.1")}\r\n");
            if (isRight)
                text.Append("Host: a\r\n");
            for (int n = random.Next(6); n > 0; n--)
                text.Append(lines[isRight ? 9 + random.Next(7) : random.Next(lines.Length)]).Append("\r\n");
            byte[] bytes = Encoding.Latin1.GetBytes(text.Append("\r\n").ToString());
            if (!isRight && random.Next(2) == 0)
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            byte[] sent = [.. bytes, .. text.ToString().Contains("chunked", StringComparison.Ordinal) ? "3\r\nabc\r\n0\r\n\r\n"u8 : "abc"u8];
            if (isRight)
                sent = bytes;

            EngineConnection one = new(s_router), two = new(s_router);
            await one.SendAsync(sent);
            await two.SendAsync(bytes[..^1]);
            await two.SendAsync(sent[(bytes.Length - 1)..]);
            string[] answers = [Undated(await one.EndAsync()), Undated(await two.EndAsync())];
            Assert.True(answers[0] == answers[1], $"{Encoding.Latin1.GetString(sent)}\n{answers[0]}\n{answers[1]}");
            served += answers[0].StartsWith("HTTP/1.1 200", StringComparison.Ordinal) ? 1 : 0;
        }

        Assert.InRange(served, 1_000, 3_500);

        // What was wrong is told in other words when it is found before all of it has come
        static string Undated(string answer) => string.Join("\r\n", answer.Split("\r\n").Where(static l => !l.StartsWith("Date: ", StringComparison.Ordinal) && !l.StartsWith("Content-Length: ", StringComparison.Ordinal))
            .Select(static l => l.StartsWith("{\"title\"", StringComparison.Ordinal) ? l[..l.IndexOf(',', StringComparison.Ordinal)] : l));
    }
}
