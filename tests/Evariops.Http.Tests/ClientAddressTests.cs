using System.Net;
using System.Text;
using Evariops.Http.Hosting;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>Whom a request is of, through the proxies that are trusted, and in spite of what clients say of themselves.</summary>
public sealed class ClientAddressTests
{
    private static readonly Router s_router = new Router().Map(Verb.Get, "/", static exchange =>
    {
        exchange.Respond("text/plain"u8, Encoding.ASCII.GetBytes($"[{exchange.Client}]"));
        return default;
    });

    [Theory]
    [InlineData("192.0.2.1:1234", "", "192.0.2.1:1234")]                                             // nobody in between
    [InlineData("192.0.2.1:1234", "198.51.100.1", "192.0.2.1:1234")]                                 // it is no proxy of ours: it may say what it likes
    [InlineData("[::ffff:192.0.2.1]:1234", "", "192.0.2.1:1234")]                                    // heard by an address of IPv6
    [InlineData("10.0.0.1:99", "", "10.0.0.1:99")]                                                   // the proxy asks for itself
    [InlineData("10.0.0.1:99", "198.51.100.1", "198.51.100.1:0")]
    [InlineData("[::ffff:10.0.0.1]:99", "198.51.100.1", "198.51.100.1:0")]
    [InlineData("10.0.0.1:99", "198.51.100.1:5678", "198.51.100.1:5678")]
    [InlineData("10.0.0.1:99", "2001:db8::1", "[2001:db8::1]:0")]
    [InlineData("10.0.0.1:99", "[2001:db8::1]:5678", "[2001:db8::1]:5678")]
    [InlineData("10.0.0.1:99", "1.1.1.1, 198.51.100.1", "198.51.100.1:0")]                           // the client said that it was 1.1.1.1
    [InlineData("10.0.0.1:99", "1.1.1.1, 198.51.100.1 ,10.0.0.2,\t10.1.2.3", "198.51.100.1:0")]      // through three of ours
    [InlineData("10.0.0.1:99", "1.1.1.1|198.51.100.1, 10.0.0.2", "198.51.100.1:0")]                  // in several fields
    [InlineData("10.0.0.1:99", "198.51.100.1|10.0.0.2", "198.51.100.1:0")]
    [InlineData("10.0.0.1:99", "10.0.0.3, 10.0.0.2", "10.0.0.3:0")]                                  // all of them ours: the first asked for itself
    [InlineData("10.0.0.1:99", "198.51.100.1, unknown", "10.0.0.1:99")]                              // it does not say
    [InlineData("10.0.0.1:99", "198.51.100.1, unknown, 10.0.0.2", "10.0.0.2:0")]
    [InlineData("10.0.0.1:99", "198.51.100.1,", "10.0.0.1:99")]
    [InlineData("[2001:db8:ffff::5]:99", "198.51.100.1", "198.51.100.1:0")]
    public async Task A_client_is_where_the_last_of_our_proxies_saw_it(string peer, string told, string client)
    {
        foreach (bool isHttp2 in (bool[])[false, true])
        {
            string[] fields = told.Split('|', StringSplitOptions.RemoveEmptyEntries);
            var connection = new EngineConnection(s_router, isHttp2) { Client = IPEndPoint.Parse(peer) };
            var proxies = new TrustedProxies([IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("2001:db8:ffff::/48")]);
            if (proxies.Has(connection.Client.Address))
                connection.Clock.Proxies = proxies;
            await connection.SendAsync(isHttp2
                ? [.. Preface, .. Frame(Headers, EndHeaders | EndStream, 1, [0x82, 0x86, 0x84, .. Literal(":authority", "a"), .. fields.SelectMany(static f => Literal("x-forwarded-for", f))])]
                : Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: a\r\n{string.Concat(fields.Select(static f => $"X-Forwarded-For: {f}\r\n"))}\r\n"));
            byte[] answer = connection.TakeAnswer();
            string body = isHttp2 ? Encoding.ASCII.GetString(Read(answer).Single(static f => f.Type == Data).Payload) : Encoding.ASCII.GetString(answer);
            Assert.EndsWith($"[{client}]", body, StringComparison.Ordinal);
        }
    }

    /// <summary>A host that does not say where its clients are.</summary>
    [Fact]
    public async Task A_client_may_not_be_known() =>
        Assert.EndsWith("[]", await EngineConnection.AnswerAsync(s_router, "GET / HTTP/1.1\r\nHost: a\r\nX-Forwarded-For: 1.1.1.1\r\n\r\n"), StringComparison.Ordinal);
}
