using System.Text;
using Evariops.Http.Tls13;

namespace Evariops.Http.Tests.Tls13;

/// <summary>What a server has unless it is told otherwise: post-quantum, and nothing else.</summary>
public sealed class StrictOpenSslHandshakeTests() : OpenSslHandshakeTests(isStrict: true)
{
    /// <summary>
    /// The key that it begins with is of a group that the server does not take: it is asked for one that is. The browsers that have ML-KEM by itself do so, once
    /// they are set to: the last of these is Chrome's list for CNSA 2.0, with its two keys.
    /// </summary>
    [Theory]
    [InlineData("X25519MLKEM768:MLKEM1024")]
    [InlineData("MLKEM768:MLKEM1024")]
    [InlineData("MLKEM1024:*X25519MLKEM768:secp384r1:secp256r1:*X25519")]
    public void A_client_is_asked_for_another_key(string groups) => Agrees(groups, hellos: 2);

    /// <summary>What a quantum computer would break is not taken, even from a client that has nothing else: that is most of them. Nor is what is only smaller.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null, null)]
    [InlineData("X25519MLKEM768:SecP256r1MLKEM768:SecP384r1MLKEM1024", null, null)]
    [InlineData("MLKEM768:MLKEM512", null, null)]
    [InlineData("MLKEM1024", "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha256:ed25519", null)]
    [InlineData("MLKEM1024", "mldsa65:mldsa44", null)]
    [InlineData("MLKEM1024", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public void A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites) => Refuses(groups, schemes, suites);

    [Theory]
    [InlineData("ML-DSA-44")]
    [InlineData("ML-DSA-65")]
    [InlineData("P-384")]
    [InlineData("RSA")]
    public void Another_certificate_is_not_taken(string key) => Assert.Throws<NotSupportedException>(() => new TestIdentity(key: key));
}

/// <summary>What a server has for browsers, when it is told so.</summary>
public sealed class WebOpenSslHandshakeTests() : OpenSslHandshakeTests(isStrict: false)
{
    /// <summary>What Chrome, Firefox and Safari begin with, as they are installed; and one that has the group, and begins with another key.</summary>
    [Theory]
    [InlineData("*X25519MLKEM768:*X25519:secp256r1:secp384r1", 1)]
    [InlineData("*X25519MLKEM768:*X25519:*secp256r1:secp384r1:secp521r1", 1)]
    [InlineData("*X25519MLKEM768:*X25519:secp256r1:secp384r1:secp521r1", 1)]
    [InlineData("X25519:X25519MLKEM768", 2)]
    public void A_browser_agrees(string groups, int hellos) => Agrees(groups, hellos, "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:rsa_pkcs1_sha256:ecdsa_secp384r1_sha384:rsa_pss_rsae_sha384", "TLS_AES_128_GCM_SHA256:TLS_AES_256_GCM_SHA384:TLS_CHACHA20_POLY1305_SHA256");

    /// <summary>X25519 is not taken by itself, nor another group in its place; and the client has to take the certificate, which is on P-384.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null, null)]
    [InlineData("SecP256r1MLKEM768:SecP384r1MLKEM1024", null, null)]
    [InlineData("MLKEM1024:MLKEM768", null, null)]
    [InlineData("X25519MLKEM768", "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:mldsa87", null)]
    [InlineData("X25519MLKEM768", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public void A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites) => Refuses(groups, schemes, suites);

    [Theory]
    [InlineData("P-256")]
    [InlineData("P-521")]
    [InlineData("RSA")]
    [InlineData("ML-DSA-87")]
    public void Another_certificate_is_not_taken(string key) => Assert.Throws<NotSupportedException>(() => new TestIdentity(TlsProfile.Web, key));
}

/// <summary>Handshakes with a client that is not ours, which checks the certificate, the signature and all that was said.</summary>
public abstract class OpenSslHandshakeTests : IDisposable
{
    private readonly TestIdentity _identity;
    private readonly string _group;

    protected OpenSslHandshakeTests(bool isStrict)
    {
        TlsProfile profile = isStrict ? TlsProfile.Strict : TlsProfile.Web;
        Assert.SkipUnless(profile.IsSupported, "The cryptography below has not all of the profile.");
        _identity = new TestIdentity(isStrict ? null : profile);
        Assert.Same(profile, _identity.Server.Profile);
        _group = isStrict ? "MLKEM1024" : "X25519MLKEM768";
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _identity?.Dispose();
    }

    protected void Agrees(string groups, int hellos, string? schemes = null, string? suites = null)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suites ?? "TLS_AES_256_GCM_SHA384", schemes: schemes);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal(hellos, server.Hellos);
    }

    protected void Refuses(string groups, string? schemes, string? suites)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suites ?? "TLS_AES_256_GCM_SHA384", schemes: schemes);
        using var server = new RecordsInMemory(_identity.Server);
        client.Shake();
        Assert.Equal(TlsAlert.HandshakeFailure, Assert.Throws<TlsException>(() => server.Receive(client.Take())).Alert);
        Assert.Empty(server.Take());
    }

    /// <summary>Bytes go from one to the other until both are done, so many at a time from the client; then each says something under the keys that they agreed on.</summary>
    private static RecordsInMemory Agree(TestIdentity identity, OpenSslClient client, string[]? protocols = null, int piece = int.MaxValue)
    {
        var server = new RecordsInMemory(identity.Server, [.. (protocols ?? []).Select(Encoding.ASCII.GetBytes)]);
        for (int turn = 0; turn < 6 && !(client.Shake() & server.Server.IsOver); turn++)
        {
            foreach (byte[] bytes in client.Take().Chunk(piece))
                server.Receive(bytes);
            client.Receive(server.Take());
        }

        Assert.True(server.Server.IsOver);
        client.Write("from the client");
        server.Receive(client.Take());
        Assert.Equal("from the client", Encoding.ASCII.GetString([.. server.Received]));
        server.Send("from the server"u8);
        client.Receive(server.Take());
        Assert.Equal("from the server", client.Read());
        return server;
    }

    [Fact]
    public void A_client_and_the_server_agree()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal(1, server.Hellos);
        Assert.Equal("localhost", Encoding.ASCII.GetString(server.Server.ServerName));
    }

    /// <summary>However its bytes come, and in whatever records.</summary>
    [Fact]
    public void A_client_may_send_byte_after_byte()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, "secp521r1:" + _group);
        Agree(_identity, client, piece: 1).Dispose();
    }

    [Theory]
    [InlineData("http/1.1,h2", "h2")]
    [InlineData("http/1.1", "http/1.1")]
    [InlineData(null, "")]
    public void The_protocol_is_the_best_that_both_have(string? offered, string expected)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group, protocols: offered?.Split(','));
        using RecordsInMemory server = Agree(_identity, client, ["h2", "http/1.1"]);
        Assert.Equal((expected, expected), (client.Protocol, Encoding.ASCII.GetString(server.Server.Protocol)));
    }
}
