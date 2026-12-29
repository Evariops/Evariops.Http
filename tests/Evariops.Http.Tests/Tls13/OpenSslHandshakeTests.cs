using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

    [Fact]
    public void A_client_and_the_server_agree()
    {
        using var client = new OpenSslClient(_identity.CertificateFile);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal(1, server.Hellos);
        Assert.Equal("localhost", Encoding.ASCII.GetString(server.Server.ServerName));
    }

    /// <summary>ML-DSA has smaller keys, and those of before are no choice: a server that is given one does not start.</summary>
    [Fact]
    public void Another_certificate_is_not_taken()
    {
        Assert.Throws<NotSupportedException>(static () => new TestIdentity(MLDsaAlgorithm.MLDsa44));
        Assert.Throws<NotSupportedException>(static () => new TestIdentity(MLDsaAlgorithm.MLDsa65));
        string directory = Directory.CreateTempSubdirectory("evariops-tls-").FullName, certificate = Path.Combine(directory, "server.crt"), file = Path.Combine(directory, "server.key");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using X509Certificate2 signed = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA384).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(certificate, signed.ExportCertificatePem());
        File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
        Assert.Throws<NotSupportedException>(() => new ServerIdentity(certificate, file));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// The key that it begins with is of a group that the server does not take: it is asked for one that is. The browsers that have ML-KEM by itself do so, once
    /// they are set to: the last of these is Chrome's list for CNSA 2.0, with its two keys.
    /// </summary>
    [Theory]
    [InlineData("X25519MLKEM768:MLKEM1024")]
    [InlineData("MLKEM768:MLKEM1024")]
    [InlineData("MLKEM1024:*X25519MLKEM768:secp384r1:secp256r1:*X25519")]
    public void A_client_is_asked_for_another_key(string groups)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups);
        using RecordsInMemory server = Agree(_identity, client);
        Assert.Equal(2, server.Hellos);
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

    /// <summary>What a quantum computer would break is not taken, even from a client that has nothing else: that is most of them. Nor is what is only smaller.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null, null)]
    [InlineData("X25519MLKEM768:SecP256r1MLKEM768:SecP384r1MLKEM1024", null, null)]
    [InlineData("MLKEM768:MLKEM512", null, null)]
    [InlineData("MLKEM1024", "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:ed25519", null)]
    [InlineData("MLKEM1024", "mldsa65:mldsa44", null)]
    [InlineData("MLKEM1024", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public void A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suites ?? "TLS_AES_256_GCM_SHA384", schemes: schemes);
        using var server = new RecordsInMemory(_identity.Server);
        client.Shake();
        Assert.Equal(TlsAlert.HandshakeFailure, Assert.Throws<TlsException>(() => server.Receive(client.Take())).Alert);
        Assert.Empty(server.Take());
    }
}
