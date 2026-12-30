using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

/// <summary>A server with both profiles: each client gets the strict one if it has all of it, else the other if it has all of that, and nothing between the two.</summary>
public sealed class TlsProfiles : IDisposable
{
    private const string Strict = "0202", Web = "11EC", MlDsa = "0906", P384 = "0503";

    private readonly TestIdentity _strict, _web;

    public TlsProfiles()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsProfile.Strict) && UnderTest.Cryptography.Supports(TlsProfile.Web), "The cryptography below has not all of the profiles.");
        (_strict, _web) = (new TestIdentity(TlsProfile.Strict), new TestIdentity(TlsProfile.Web));
    }

    public void Dispose()
    {
        _strict?.Dispose();
        _web?.Dispose();
    }

    private TlsEcho Serve() => new([_web.Server, _strict.Server]);

    /// <summary>A client that has the keys of one profile, and says what a test wants of the groups, the signatures, and the groups that it has a key for.</summary>
    private static TlsClient Client(bool isStrict, string groups, string schemes, bool hasKey = true)
    {
        var client = new TlsClient(isStrict);
        client.Hello.With(Groups, Vector(Convert.FromHexString(groups))).With(Schemes, Vector(Convert.FromHexString(schemes))).Also(PskModes, 1, 1);
        if (!hasKey)
            client.Hello.With(Shares, Vector(Share(isStrict ? 0x11EC : 0x0202, new byte[1216])));
        return client;
    }

    /// <summary>The client agrees with the server, by the profile whose keys it has: another, and it would not understand a word of the answer.</summary>
    private static async Task AgreeAsync(TlsClient client, TlsEcho server, byte[] hello)
    {
        await server.SendAsync(hello);
        client.Hear(server.TakeAnswer());
        await server.SendAsync([.. client.Finish(), .. client.Seal(23, (byte)'a')]);
        client.Hear(server.TakeAnswer());
        Assert.True(server.IsAgreed);
        Assert.Equal((byte)'a', Assert.Single(client.Heard[^1].Text));
    }

    /// <summary>Who has the strict profile gets it, whatever else it has and whatever it would rather have. What is of one alone does not count.</summary>
    [Theory]
    [InlineData(true, Strict, MlDsa)]
    [InlineData(false, Web, P384)]
    [InlineData(true, Web + Strict, P384 + MlDsa)]
    [InlineData(true, Strict + Web, MlDsa + P384)]
    [InlineData(false, Web + Strict, P384)] // Firefox, once it is told to take MLKEM1024
    [InlineData(false, "001D" + Web, "0905" + P384 + MlDsa)]
    public async Task A_client_gets_the_best_that_it_has(bool isStrict, string groups, string schemes)
    {
        using TlsClient client = Client(isStrict, groups, schemes);
        await AgreeAsync(client, Serve(), client.SayHello());
    }

    /// <summary>The key exchange of one with the signature of the other is no profile.</summary>
    [Theory]
    [InlineData(true, Strict, P384)]
    [InlineData(false, Web, MlDsa)]
    [InlineData(false, "001D0018", P384 + MlDsa)]
    public async Task A_client_with_half_of_each_is_refused(bool hasStrictKey, string groups, string schemes)
    {
        using TlsClient client = Client(hasStrictKey, groups, schemes);
        TlsEcho server = Serve();
        await server.SendAsync(client.SayHello());
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        Assert.Equal([21, 3, 3, 0, 2, 2, (byte)TlsAlert.HandshakeFailure], server.TakeAnswer());
    }

    /// <summary>One that has both, and a key for the web one only, as it would for most servers: it is asked for the other, which is worth the time.</summary>
    [Fact]
    public async Task A_client_is_asked_for_the_key_of_the_strict_profile()
    {
        using TlsClient client = Client(isStrict: true, Web + Strict, P384 + MlDsa, hasKey: false);
        TlsEcho server = Serve();
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        client.Hello.With(Shares, Vector(Share(0x0202, client.Hello.Key)));
        await AgreeAsync(client, server, client.SayHello());
    }

    /// <summary>Once it was asked for a key, the client is held to that profile.</summary>
    [Fact]
    public async Task A_client_does_not_go_to_the_other_profile_under_way()
    {
        using TlsClient client = Client(isStrict: true, Web + Strict, P384 + MlDsa, hasKey: false), other = Client(isStrict: false, Web, P384);
        TlsEcho server = Serve();
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        client.Hello.With(Groups, Vector(Convert.FromHexString(Web))).With(Shares, Vector(Share(0x11EC, other.Hello.Key)));
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        Assert.False(server.IsAgreed);
        Assert.Equal([2, (byte)TlsAlert.HandshakeFailure], client.Heard[^1].Text);
    }

    /// <summary>A session is of its profile, with which its client goes on; and it takes nobody from the strict one to the other.</summary>
    [Fact]
    public async Task A_session_is_of_its_profile()
    {
        foreach (bool isStrict in (bool[])[true, false])
        {
            using TlsClient first = Client(isStrict, isStrict ? Strict : Web, isStrict ? MlDsa : P384), next = Client(isStrict, isStrict ? Strict : Web, isStrict ? MlDsa : P384);
            await AgreeAsync(first, Serve(), first.SayHello());
            await AgreeAsync(next, Serve(), next.SayHello([first.Sessions[0]]));
            Assert.Equal(0, next.Resumed);
            if (isStrict)
                continue;
            using TlsClient both = Client(isStrict: true, Web + Strict, P384 + MlDsa);
            await AgreeAsync(both, Serve(), both.SayHello([first.Sessions[1]]));
            Assert.Equal(-1, both.Resumed);
        }
    }

    /// <summary>The host goes before the profile: a strict certificate of another host is of no use to the client. Of its host, the strict one goes first, even by a star.</summary>
    [Theory]
    [InlineData(true, "a.example", true)]
    [InlineData(true, "b.example", false)]
    [InlineData(true, "c.example", true)]
    [InlineData(true, null, true)]
    [InlineData(false, "a.example", false)]
    [InlineData(false, "c.example", false)]
    public async Task A_client_gets_the_best_of_its_host(bool hasBoth, string? host, bool getsStrict)
    {
        using TestIdentity strict = new(TlsProfile.Strict, hosts: ["*.a.example", "a.example"]), web = new(TlsProfile.Web, hosts: ["a.example", "b.example", "x.a.example"]);
        foreach (string? one in host == "a.example" ? [host, "x.a.example"] : (string?[])[host])
        {
            using TlsClient client = Client(getsStrict, hasBoth ? Web + Strict : Web, hasBoth ? P384 + MlDsa : P384);
            if (one is not null)
                client.Hello.Also(ServerName, Vector([0, .. Vector(System.Text.Encoding.ASCII.GetBytes(one))]));
            await AgreeAsync(client, new TlsEcho([web.Server, strict.Server]), client.SayHello());
            Assert.Equal((getsStrict ? strict : web).Server.Identity.Message, client.Certificate);
        }
    }
}
