using System.Text;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

public sealed class CnsaTlsHosts() : TlsHosts(isCnsa: true);

public sealed class BrowserTlsHosts() : TlsHosts(isCnsa: false);

/// <summary>Which certificate a client gets by the host that it asks for (RFC 6066, 3; RFC 9525, 6.3), and what it goes on with when that is renewed under its feet.</summary>
public abstract class TlsHosts : IDisposable
{
    private readonly bool _isCnsa;
    private readonly TestIdentity _first, _named, _star;
    private readonly List<TlsClient> _clients = [];

    protected TlsHosts(bool isCnsa)
    {
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(TlsCryptography.OfSystem.Supports(kind), "The cryptography below has not all of this.");
        _isCnsa = isCnsa;
        _first = new TestIdentity(kind, hosts: ["first.example"]);
        _star = new TestIdentity(kind, hosts: ["*.example", "*.deep.example"]);
        _named = new TestIdentity(kind, hosts: ["a.example", "b.example"]);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (TlsClient client in _clients)
            client.Dispose();
        _first?.Dispose();
        _star?.Dispose();
        _named?.Dispose();
    }

    private TlsEcho Serve() => new([_first.Server, _star.Server, _named.Server]);

    private static byte[] Name(string host) => Vector([0, .. Vector(Encoding.ASCII.GetBytes(host))]);

    private TlsClient NewClient(string? host)
    {
        var client = new TlsClient(_isCnsa);
        _clients.Add(client);
        if (host is not null)
            client.Hello.Also(ServerName, Name(host));
        client.Hello.Also(PskModes, 1, 1);
        return client;
    }

    /// <summary>The client finishes, and gets back what it says.</summary>
    private static async Task FinishAsync(TlsClient client, TlsEcho server)
    {
        await server.SendAsync([.. client.Finish(), .. client.Seal(23, (byte)'a')]);
        client.Hear(server.TakeAnswer());
        Assert.True(server.IsAgreed);
        Assert.Equal((byte)'a', Assert.Single(client.Heard[^1].Text));
    }

    private async Task<TlsClient> AgreeAsync(string? host, params TlsClient.Session[] sessions)
    {
        TlsClient client = NewClient(host);
        TlsEcho server = Serve();
        await server.SendAsync(sessions.Length == 0 ? client.SayHello() : client.SayHello(sessions));
        client.Hear(server.TakeAnswer());
        await FinishAsync(client, server);
        return client;
    }

    // ---- The host -------------------------------------------------------------------------------------------------

    /// <summary>The one that names it goes before the one that has a star for it, whatever their order; a star is one label, the first; and the first certificate is for all others.</summary>
    [Theory]
    [InlineData(null, "first")]
    [InlineData("first.example", "first")]
    [InlineData("a.example", "named")]
    [InlineData("b.example", "named")]
    [InlineData("A.eXample", "named")]
    [InlineData("c.example", "star")]
    [InlineData("C.EXAMPLE", "star")]
    [InlineData("x.deep.example", "star")]
    [InlineData("deep.example", "star")]
    [InlineData("x.y.deep.example", "first")]
    [InlineData("example", "first")]
    [InlineData(".example", "first")]
    [InlineData("a.example.org", "first")]
    [InlineData("aa.exampl", "first")]
    [InlineData("127.0.0.1", "first")]
    public async Task A_client_gets_the_certificate_of_its_host(string? host, string expected)
    {
        TestIdentity identity = expected switch { "first" => _first, "star" => _star, _ => _named };
        Assert.Equal(identity.Server.Identity.Message, (await AgreeAsync(host)).Certificate);
    }

    /// <summary>RFC 9846, 4.7.1: a client goes on with a session where the certificate that it was shown is good, and the server shows the other elsewhere.</summary>
    [Fact]
    public async Task A_session_is_of_the_hosts_of_its_certificate()
    {
        TlsClient first = await AgreeAsync("a.example");
        Assert.Equal(0, (await AgreeAsync("b.example", first.Sessions[0])).Resumed);
        TlsClient other = await AgreeAsync("c.example", first.Sessions[1]);
        Assert.Equal(-1, other.Resumed);
        Assert.Equal(_star.Server.Identity.Message, other.Certificate);
    }

    /// <summary>RFC 9846, 4.2.2: the second hello is the first but for what was asked.</summary>
    [Theory]
    [InlineData("a.example", "a.example", true)]
    [InlineData("a.example", "c.example", false)]
    [InlineData(null, "a.example", false)]
    public async Task A_client_does_not_go_to_another_host_under_way(string? host, string then, bool isTaken)
    {
        TlsClient client = NewClient(host);
        TlsEcho server = Serve();
        await BeginWithoutKeyAsync(client, server);
        client.Hello.With(ServerName, Name(then));
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        if (isTaken)
            await FinishAsync(client, server);
        else
            Assert.Equal([2, (byte)TlsAlert.IllegalParameter], client.Heard[^1].Text);
    }

    /// <summary>The client has the group, and begins with a key of another: it is asked for one of that, which it has next.</summary>
    private static async Task BeginWithoutKeyAsync(TlsClient client, TlsEcho server)
    {
        client.Hello.With(Shares, Vector(Share(client.Hello.OtherGroup, new byte[1216])));
        await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        Assert.Empty(client.Flight);
        client.Hello.With(Shares, Vector(Share(client.Hello.Group, client.Hello.Key)));
    }

    // ---- Renewing -------------------------------------------------------------------------------------------------

    /// <summary>What was begun with a certificate ends with it, wherever the client was. The next gets the new one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_handshake_ends_with_the_certificate_that_it_began_with(bool isAskedAgain)
    {
        byte[] before = _named.Server.Identity.Message;
        TlsClient client = NewClient("a.example");
        TlsEcho server = Serve();
        if (isAskedAgain)
            await BeginWithoutKeyAsync(client, server);
        else
            await server.SendAsync(client.SayHello());
        _named.Replace();
        _named.Server.Renew();
        if (isAskedAgain)
            await server.SendAsync(client.SayHello());
        client.Hear(server.TakeAnswer());
        await FinishAsync(client, server);
        Assert.Equal(before, client.Certificate);

        TlsClient next = await AgreeAsync("a.example", client.Sessions[0]); // of a certificate that is no more
        Assert.Equal(-1, next.Resumed);
        Assert.Equal(_named.Server.Identity.Message, next.Certificate);
        Assert.NotEqual(before, next.Certificate);
    }

    /// <summary>The files were read again, and hold what they did: nobody has to begin anew.</summary>
    [Fact]
    public async Task Sessions_go_on_while_the_certificate_is_the_same()
    {
        TlsClient first = await AgreeAsync("a.example");
        File.SetLastWriteTimeUtc(_named.CertificateFile, DateTime.UtcNow.AddMinutes(1));
        _named.Server.Renew();
        Assert.Equal(0, (await AgreeAsync("a.example", first.Sessions[0])).Resumed);
    }

    /// <summary>It may be of other hosts than the one from before.</summary>
    [Fact]
    public async Task A_renewed_certificate_is_chosen_by_its_own_hosts()
    {
        using var other = new TestIdentity(_named.Server.Signature, hosts: ["new.example.org"]);
        File.Copy(other.CertificateFile, _named.CertificateFile, overwrite: true);
        File.Copy(other.KeyFile, _named.KeyFile, overwrite: true);
        _named.Server.Renew();
        Assert.Equal(other.Server.Identity.Message, (await AgreeAsync("new.example.org")).Certificate);
        Assert.Equal(_star.Server.Identity.Message, (await AgreeAsync("a.example")).Certificate);
    }
}
