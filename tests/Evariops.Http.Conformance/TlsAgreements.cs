using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

/// <summary>
/// What a client and a server agree on, that has several key exchanges and several certificates: the best key exchange that both have, and a certificate that the client takes. TLS 1.3 has the one know nothing of the other, but
/// that who takes a signature of ML-DSA may trust nobody who gives such a certificate.
/// </summary>
public sealed class TlsAgreements : IDisposable
{
    private const string MlKem1024 = "0202", X25519MlKem768 = "11EC", X25519 = "001D", MlDsa = "0906", P384 = "0503";

    private readonly TestIdentity _lattice, _curve;

    public TlsAgreements()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsSignature.MLDsa87) && UnderTest.Cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of these.");
        (_lattice, _curve) = (new TestIdentity(TlsSignature.MLDsa87), new TestIdentity(TlsSignature.EcdsaP384));
    }

    public void Dispose()
    {
        _lattice?.Dispose();
        _curve?.Dispose();
    }

    private TlsEcho Serve() => new([_curve.Server, _lattice.Server]);

    /// <summary>A client that has a key of MLKEM1024, or of X25519MLKEM768, and says what a test wants of the groups, the signatures, and the groups that it has a key for.</summary>
    private static TlsClient Client(bool isMlKem1024, string groups, string schemes, bool hasKey = true)
    {
        var client = new TlsClient(isMlKem1024);
        client.Hello.With(Groups, Vector(Convert.FromHexString(groups))).With(Schemes, Vector(Convert.FromHexString(schemes))).Also(PskModes, 1, 1);
        if (!hasKey)
            client.Hello.With(Shares, Vector(Share(isMlKem1024 ? 0x11EC : 0x0202, new byte[1216])));
        return client;
    }

    /// <summary>The client agrees with the server, by the group that it has a key of: another, and it would not understand a word of the answer.</summary>
    private static async Task AgreeAsync(TlsClient client, TlsEcho server, byte[] hello)
    {
        await server.SendAsync(hello);
        client.Hear(server.TakeAnswer());
        await server.SendAsync([.. client.Finish(), .. client.Seal(23, (byte)'a')]);
        client.Hear(server.TakeAnswer());
        Assert.True(server.IsAgreed);
        Assert.Equal((byte)'a', Assert.Single(client.Heard[^1].Text));
    }

    private static async Task RefusesAsync(TlsClient client, TlsEcho server)
    {
        await server.SendAsync(client.SayHello());
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        Assert.Equal([21, 3, 3, 0, 2, 2, (byte)TlsAlert.HandshakeFailure], server.TakeAnswer());
    }

    /// <summary>In whatever order it says them.</summary>
    [Theory]
    [InlineData(true, MlKem1024, MlDsa, true)]
    [InlineData(false, X25519MlKem768, P384, false)]
    [InlineData(true, X25519MlKem768 + MlKem1024, P384 + MlDsa, true)]
    [InlineData(true, MlKem1024 + X25519MlKem768, MlDsa + P384, true)]
    [InlineData(true, X25519MlKem768 + MlKem1024, P384, false)] // Firefox, once it is told to take MLKEM1024
    [InlineData(true, MlKem1024, P384, false)]
    [InlineData(false, X25519 + X25519MlKem768, "0905" + MlDsa + "0403" + P384, false)] // curl on OpenSSL 3.5, that trusts nobody who gives a certificate of ML-DSA
    [InlineData(false, X25519MlKem768, MlDsa, true)] // and who takes nothing else
    public async Task A_client_gets_the_best_that_it_has(bool isMlKem1024, string groups, string schemes, bool getsMlDsa)
    {
        using TlsClient client = Client(isMlKem1024, groups, schemes);
        await AgreeAsync(client, Serve(), client.SayHello());
        Assert.Equal((getsMlDsa ? _lattice : _curve).Server.Identity.Message, client.Certificate);
    }

    [Theory]
    [InlineData(X25519 + "0018", P384 + MlDsa)] // X25519 alone is not taken by who does not name it
    [InlineData("0201" + "0200", P384 + MlDsa)] // nor the smaller sizes of ML-KEM
    [InlineData(X25519MlKem768 + MlKem1024, "0905" + "0403" + "0804")]
    public async Task A_client_that_has_none_is_refused(string groups, string schemes)
    {
        using TlsClient client = Client(isMlKem1024: false, groups, schemes);
        await RefusesAsync(client, Serve());
    }

    /// <summary>What an endpoint does not name is not taken there, though another endpoint has the same certificate and takes it.</summary>
    [Theory]
    [InlineData(TlsKeyExchanges.MLKem1024, true)]
    [InlineData(TlsKeyExchanges.X25519MLKem768, false)]
    public async Task An_endpoint_takes_what_it_names_and_nothing_else(TlsKeyExchanges named, bool isMlKem1024)
    {
        foreach (TestIdentity identity in (TestIdentity[])[_lattice, _curve])
        {
            using TlsClient has = Client(isMlKem1024, X25519 + MlKem1024 + X25519MlKem768, P384 + MlDsa), lacks = Client(!isMlKem1024, X25519 + (isMlKem1024 ? X25519MlKem768 : MlKem1024), P384 + MlDsa);
            await AgreeAsync(has, new TlsEcho(identity.Server, keyExchanges: named), has.SayHello());
            await RefusesAsync(lacks, new TlsEcho(identity.Server, keyExchanges: named));
        }
    }

    /// <summary>One that has both, and a key for the other group only, as it would for most servers: it is asked for that of the best, which is worth the time.</summary>
    [Fact]
    public async Task A_client_is_asked_for_the_key_of_the_best_that_it_has()
    {
        using TlsClient client = Client(isMlKem1024: true, X25519MlKem768 + MlKem1024, P384 + MlDsa, hasKey: false);
        TlsEcho server = Serve();
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        client.Hello.With(Shares, Vector(Share(0x0202, client.Hello.Key)));
        await AgreeAsync(client, server, client.SayHello());
        Assert.Equal(_lattice.Server.Identity.Message, client.Certificate);
    }

    /// <summary>Once it was asked for a key, the client is held to that group, and to the certificate that it would be shown.</summary>
    [Theory]
    [InlineData(X25519MlKem768, P384 + MlDsa)]
    [InlineData(X25519MlKem768 + MlKem1024, P384)]
    public async Task A_client_does_not_go_to_something_else_under_way(string groups, string schemes)
    {
        using TlsClient client = Client(isMlKem1024: true, X25519MlKem768 + MlKem1024, P384 + MlDsa, hasKey: false), other = Client(isMlKem1024: false, X25519MlKem768, P384);
        TlsEcho server = Serve();
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        client.Hello.With(Groups, Vector(Convert.FromHexString(groups))).With(Schemes, Vector(Convert.FromHexString(schemes)));
        client.Hello.With(Shares, Vector(groups == X25519MlKem768 ? Share(0x11EC, other.Hello.Key) : Share(0x0202, client.Hello.Key)));
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        Assert.False(server.IsAgreed);
        Assert.Equal([2, (byte)TlsAlert.HandshakeFailure], client.Heard[^1].Text);
    }

    /// <summary>A session is of its certificate: it goes on by any key exchange, for that is made anew, and takes nobody to another certificate.</summary>
    [Fact]
    public async Task A_session_is_of_its_certificate()
    {
        foreach (bool isMlKem1024 in (bool[])[true, false])
        {
            string groups = isMlKem1024 ? MlKem1024 : X25519MlKem768, schemes = isMlKem1024 ? MlDsa : P384;
            using TlsClient first = Client(isMlKem1024, groups, schemes), next = Client(isMlKem1024, groups, schemes), byOther = Client(!isMlKem1024, isMlKem1024 ? X25519MlKem768 : MlKem1024, schemes);
            await AgreeAsync(first, Serve(), first.SayHello());
            await AgreeAsync(next, Serve(), next.SayHello([first.Sessions[0]]));
            Assert.Equal(0, next.Resumed);
            await AgreeAsync(byOther, Serve(), byOther.SayHello([first.Sessions[1]]));
            Assert.Equal(0, byOther.Resumed);
            if (isMlKem1024)
                continue;
            using TlsClient both = Client(isMlKem1024: true, X25519MlKem768 + MlKem1024, P384 + MlDsa);
            await AgreeAsync(both, Serve(), both.SayHello([next.Sessions[0]]));
            Assert.Equal(-1, both.Resumed);
        }
    }

    /// <summary>The host goes before the signature: a certificate of another host is of no use to the client, however it signs. Of its host, the best goes first, even by a star.</summary>
    [Theory]
    [InlineData(true, "a.example", true)]
    [InlineData(true, "b.example", false)]
    [InlineData(true, "c.example", true)]
    [InlineData(true, null, true)]
    [InlineData(false, "a.example", false)]
    [InlineData(false, "c.example", false)]
    [InlineData(false, "d.example", true)] // that has no other
    [InlineData(false, null, false)]
    public async Task A_client_gets_the_best_of_its_host(bool isMlKem1024, string? host, bool getsMlDsa)
    {
        using TestIdentity lattice = new(TlsSignature.MLDsa87, hosts: ["*.a.example", "a.example", "d.example"]), curve = new(TlsSignature.EcdsaP384, hosts: ["a.example", "b.example", "x.a.example"]);
        foreach (string? one in host == "a.example" ? [host, "x.a.example"] : (string?[])[host])
        {
            using TlsClient client = Client(isMlKem1024, isMlKem1024 ? X25519MlKem768 + MlKem1024 : X25519MlKem768, P384 + MlDsa);
            if (one is not null)
                client.Hello.Also(ServerName, Vector([0, .. Vector(System.Text.Encoding.ASCII.GetBytes(one))]));
            await AgreeAsync(client, new TlsEcho([curve.Server, lattice.Server]), client.SayHello());
            Assert.Equal((getsMlDsa ? lattice : curve).Server.Identity.Message, client.Certificate);
        }
    }
}
