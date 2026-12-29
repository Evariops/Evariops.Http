using System.Security.Cryptography;
using System.Text;
using Evariops.Http.Tls13;

namespace Evariops.Http.Tests.Tls13;

/// <summary>Handshakes with a client that is not ours, which checks the certificate, the signature and all that was said.</summary>
public sealed class OpenSslHandshakeTests : IDisposable
{
    private readonly TestIdentity _identity;

    public OpenSslHandshakeTests()
    {
        Assert.SkipUnless(TestIdentity.IsPossible, "The cryptography below has no ML-DSA nor ML-KEM.");
        _identity = new TestIdentity();
    }

    public void Dispose() => _identity?.Dispose();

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

    [Theory]
    [InlineData("TLS_AES_128_GCM_SHA256", (int)TlsSuite.Aes128GcmSha256)]
    [InlineData("TLS_AES_256_GCM_SHA384", (int)TlsSuite.Aes256GcmSha384)]
    [InlineData("TLS_CHACHA20_POLY1305_SHA256", (int)TlsSuite.ChaCha20Poly1305Sha256)]
    public void Every_suite_agrees(string suite, int expected)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, suites: suite);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal(((TlsSuite)expected, KeyGroup.MlKem1024, 1), (server.Server.Suite, server.Server.Group, server.Hellos));
        Assert.Equal("localhost", Encoding.ASCII.GetString(server.Server.ServerName));
    }

    [Theory]
    [InlineData(44)]
    [InlineData(65)]
    [InlineData(87)]
    public void Every_key_of_a_certificate_signs(int level)
    {
        using var identity = new TestIdentity(level == 44 ? MLDsaAlgorithm.MLDsa44 : level == 65 ? MLDsaAlgorithm.MLDsa65 : MLDsaAlgorithm.MLDsa87);
        using var client = new OpenSslClient(identity.CertificateFile, schemes: $"mldsa{level}");
        using RecordsInMemory server = Agree(identity, client);
        Assert.Equal(level, identity.Server.Scheme switch { SignatureScheme.MlDsa44 => 44, SignatureScheme.MlDsa65 => 65, _ => 87 });
    }

    /// <summary>
    /// The key that it begins with is of a group that the server does not take: it is asked for one that is. The browsers that have ML-KEM by itself do so, once
    /// they are set to: the last of these is Chrome's list for CNSA 2.0, with its two keys.
    /// </summary>
    [Theory]
    [InlineData("X25519MLKEM768:MLKEM1024", "TLS_AES_128_GCM_SHA256")]
    [InlineData("MLKEM768:MLKEM1024", "TLS_CHACHA20_POLY1305_SHA256")]
    [InlineData("MLKEM1024:*X25519MLKEM768:secp384r1:secp256r1:*X25519", "TLS_AES_256_GCM_SHA384")]
    public void A_client_is_asked_for_another_key(string groups, string suite)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suite);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal((KeyGroup.MlKem1024, 2), (server.Server.Group, server.Hellos));
    }

    /// <summary>However its bytes come, and in whatever records.</summary>
    [Fact]
    public void A_client_may_send_byte_after_byte()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, "X25519MLKEM768:MLKEM1024");
        Agree(_identity, client, piece: 1).Dispose();
    }

    [Theory]
    [InlineData("http/1.1,h2", "h2")]
    [InlineData("http/1.1", "http/1.1")]
    [InlineData(null, "")]
    public void The_protocol_is_the_best_that_both_have(string? offered, string expected)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, protocols: offered?.Split(','));
        using RecordsInMemory server = Agree(_identity, client, ["h2", "http/1.1"]);
        Assert.Equal((expected, expected), (client.Protocol, Encoding.ASCII.GetString(server.Server.Protocol)));
    }

    /// <summary>What a quantum computer would break is not taken, even from a client that has nothing else: that is most of them.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null)]
    [InlineData("X25519MLKEM768:SecP256r1MLKEM768:SecP384r1MLKEM1024", null)]
    [InlineData("MLKEM768:MLKEM512", null)] // which is, but by what few have
    [InlineData("MLKEM1024", "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:ed25519")]
    public void A_client_that_is_not_post_quantum_is_refused(string groups, string? schemes)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, schemes: schemes);
        using var server = new RecordsInMemory(_identity.Server);
        client.Shake();
        Assert.Equal(TlsAlert.HandshakeFailure, Assert.Throws<TlsException>(() => server.Receive(client.Take())).Alert);
        Assert.Empty(server.Take());
    }
}
