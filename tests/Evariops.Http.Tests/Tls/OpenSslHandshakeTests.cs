using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

public sealed class StrictOpenSslHandshakeTests() : StrictHandshakeTests(isAwsLc: false);

public sealed class StrictAwsLcHandshakeTests() : StrictHandshakeTests(isAwsLc: true);

public sealed class WebOpenSslHandshakeTests() : WebHandshakeTests(isAwsLc: false);

public sealed class WebAwsLcHandshakeTests() : WebHandshakeTests(isAwsLc: true);

public sealed class CompatibleOpenSslHandshakeTests() : CompatibleHandshakeTests(isAwsLc: false);

public sealed class CompatibleAwsLcHandshakeTests() : CompatibleHandshakeTests(isAwsLc: true);

/// <summary>What a server has unless it is told otherwise: post-quantum, and nothing else.</summary>
public abstract class StrictHandshakeTests(bool isAwsLc) : OpenSslHandshakeTests(TlsProfile.Strict, "MLKEM1024", isAwsLc)
{
    /// <summary>
    /// The key that it begins with is of a group that the server does not take: it is asked for one that is. The browsers that have ML-KEM by itself do so, once
    /// they are set to: the last of these is Chrome's list for CNSA 2.0, with its two keys.
    /// </summary>
    [Theory]
    [InlineData("X25519MLKEM768:MLKEM1024")]
    [InlineData("MLKEM768:MLKEM1024")]
    [InlineData("MLKEM1024:*X25519MLKEM768:secp384r1:secp256r1:*X25519")]
    public Task A_client_is_asked_for_another_key(string groups) => AgreesAsync(groups, hellos: 2);

    /// <summary>What a quantum computer would break is not taken, even from a client that has nothing else: that is most of them. Nor is what is only smaller.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null, null)]
    [InlineData("X25519MLKEM768:SecP256r1MLKEM768:SecP384r1MLKEM1024", null, null)]
    [InlineData("MLKEM768:MLKEM512", null, null)]
    [InlineData("MLKEM1024", "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha256:ed25519", null)]
    [InlineData("MLKEM1024", "mldsa65:mldsa44", null)]
    [InlineData("MLKEM1024", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public Task A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites) => RefusesAsync(groups, schemes, suites);

    [Theory]
    [InlineData("ML-DSA-44")]
    [InlineData("ML-DSA-65")]
    [InlineData("P-384")]
    [InlineData("RSA")]
    public void Another_certificate_is_not_taken(string key) => Assert.Throws<NotSupportedException>(() => new TestIdentity(key: key));
}

/// <summary>What a server has for browsers, when it is told so.</summary>
public abstract class WebHandshakeTests(bool isAwsLc) : OpenSslHandshakeTests(TlsProfile.Web, "X25519MLKEM768", isAwsLc)
{
    /// <summary>What Chrome, Firefox and Safari begin with, as they are installed; and one that has the group, and begins with another key.</summary>
    [Theory]
    [InlineData("*X25519MLKEM768:*X25519:secp256r1:secp384r1", 1)]
    [InlineData("*X25519MLKEM768:*X25519:*secp256r1:secp384r1:secp521r1", 1)]
    [InlineData("*X25519MLKEM768:*X25519:secp256r1:secp384r1:secp521r1", 1)]
    [InlineData("X25519:X25519MLKEM768", 2)]
    public Task A_browser_agrees(string groups, int hellos) => AgreesAsync(groups, hellos, "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:rsa_pkcs1_sha256:ecdsa_secp384r1_sha384:rsa_pss_rsae_sha384", "TLS_AES_128_GCM_SHA256:TLS_AES_256_GCM_SHA384:TLS_CHACHA20_POLY1305_SHA256");

    /// <summary>X25519 is not taken by itself, nor another group in its place; and the client has to take the certificate, which is on P-384.</summary>
    [Theory]
    [InlineData("X25519:P-256:P-384", null, null)]
    [InlineData("SecP256r1MLKEM768:SecP384r1MLKEM1024", null, null)]
    [InlineData("MLKEM1024:MLKEM768", null, null)]
    [InlineData("X25519MLKEM768", "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:mldsa87", null)]
    [InlineData("X25519MLKEM768", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public Task A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites) => RefusesAsync(groups, schemes, suites);

    [Theory]
    [InlineData("P-256")]
    [InlineData("P-521")]
    [InlineData("RSA")]
    [InlineData("ML-DSA-87")]
    public void Another_certificate_is_not_taken(string key) => Assert.Throws<NotSupportedException>(() => new TestIdentity(TlsProfile.Web, key));
}

/// <summary>What a server has for what is older, when it is told so, with a certificate of RSA.</summary>
public abstract class CompatibleHandshakeTests(bool isAwsLc) : OpenSslHandshakeTests(TlsProfile.Compatible, "X25519", isAwsLc)
{
    /// <summary>What OpenSSL 3.0 to 3.4 begins with, and one that begins with a group that is not taken; then who has what is post-quantum: it gets that, though it has to be asked for the key.</summary>
    [Theory]
    [InlineData("X25519:P-256:X448:P-521:P-384", 1, "X25519")]
    [InlineData("P-256:X25519", 2, "X25519")]
    [InlineData("*X25519MLKEM768:*X25519:P-256:P-384", 1, "X25519MLKEM768")]
    [InlineData("*X25519:*X25519MLKEM768", 1, "X25519MLKEM768")]
    [InlineData("X25519:X25519MLKEM768", 2, "X25519MLKEM768")]
    public Task A_client_gets_the_best_that_it_has(string groups, int hellos, string group) =>
        AgreesAsync(groups, hellos, "ecdsa_secp256r1_sha256:rsa_pss_rsae_sha256:rsa_pkcs1_sha256", "TLS_AES_256_GCM_SHA384:TLS_CHACHA20_POLY1305_SHA256:TLS_AES_128_GCM_SHA256", group);

    /// <summary>The keys that public authorities sign, by either key exchange; and a client that comes back is not shown the certificate again.</summary>
    [Theory]
    [InlineData("RSA-2048")]
    [InlineData("RSA-3072")]
    [InlineData("RSA-4096")]
    public async Task A_key_has_2048_bits_or_more(string key)
    {
        using var identity = new TestIdentity(TlsProfile.Compatible, key);
        foreach (string group in (string[])["X25519", "X25519MLKEM768"])
        {
            using var first = new OpenSslClient(identity.CertificateFile, group, schemes: "rsa_pss_rsae_sha256");
            await AgreeAsync(first, identity: identity.Server);
            Assert.Equal((group, false), (first.Group?.Replace("x25519", "X25519", StringComparison.Ordinal), first.IsResumed));
            using var again = new OpenSslClient(identity.CertificateFile, group, schemes: "rsa_pss_rsae_sha256");
            again.Resume(first);
            await AgreeAsync(again, identity: identity.Server);
            Assert.True(again.IsResumed);
        }

        Assert.True(identity.Server.Identity.IsSignedBy(Cryptography));
    }

    /// <summary>It goes that far, and no further.</summary>
    [Theory]
    [InlineData("P-256:P-384:P-521:X448", null, null)]
    [InlineData("MLKEM1024:MLKEM768:SecP256r1MLKEM768", null, null)]
    [InlineData("X25519", "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha384:rsa_pss_pss_sha256:mldsa87", null)]
    [InlineData("X25519", null, "TLS_AES_128_GCM_SHA256:TLS_CHACHA20_POLY1305_SHA256")]
    public Task A_client_without_the_profile_is_refused(string groups, string? schemes, string? suites) => RefusesAsync(groups, schemes, suites);

    [Theory]
    [InlineData("RSA-1024")]
    [InlineData("P-256")]
    [InlineData("P-384")]
    [InlineData("ML-DSA-87")]
    public void Another_certificate_is_not_taken(string key) => Assert.Throws<NotSupportedException>(() => new TestIdentity(TlsProfile.Compatible, key));
}

/// <summary>Handshakes with a client that is not ours, which checks the certificate, the signature and all that was said.</summary>
public abstract class OpenSslHandshakeTests : IDisposable
{
    private readonly TlsCryptography _cryptography;

    /// <summary>By whose algorithms the server has its TLS.</summary>
    private protected TlsCryptography Cryptography => _cryptography;

    private readonly TestIdentity _identity;
    private readonly string _group;

    /// <param name="profile">That of the server.</param>
    /// <param name="group">The one key exchange of a client that has all of it.</param>
    /// <param name="isAwsLc">By whose algorithms the server has it.</param>
    protected OpenSslHandshakeTests(TlsProfile profile, string group, bool isAwsLc)
    {
        _cryptography = isAwsLc ? UnderTest.AwsLc : UnderTest.Cryptography;
        Assert.SkipUnless(_cryptography.Supports(profile), "The cryptography below has not all of the profile.");
        _identity = new TestIdentity(profile == TlsProfile.Strict ? null : profile);
        Assert.Same(profile, _identity.Server.Profile);
        _group = group;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _identity?.Dispose();
    }

    protected async Task AgreesAsync(string groups, int hellos, string? schemes = null, string? suites = null, string? group = null)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suites ?? "TLS_AES_256_GCM_SHA384", schemes: schemes);
        Assert.Equal(hellos, (await AgreeAsync(client)).Hellos);
        Assert.Equal(group ?? _group, client.Group, ignoreCase: true);
    }

    protected async Task RefusesAsync(string groups, string? schemes, string? suites)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, groups, suites ?? "TLS_AES_256_GCM_SHA384", schemes: schemes);
        var server = new TlsEcho(_identity.Server, cryptography: _cryptography);
        client.Shake();
        await server.SendAsync(client.Take());
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        byte[] answer = server.TakeAnswer();
        Assert.Equal([21, 3, 3, 0, 2, 2, (byte)TlsAlert.HandshakeFailure], answer); // and nothing else
        client.Receive(answer);
        Assert.Contains("handshake failure", Assert.Throws<IOException>(() => client.Shake()).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Bytes go from one to the other until both are done, so many at a time from the client; then each says something under the keys that they agreed on. Gives the
    /// hellos of the server too: 2, when it asked for another.
    /// </summary>
    private protected async Task<(TlsEcho Server, int Hellos)> AgreeAsync(OpenSslClient client, string[]? protocols = null, int piece = int.MaxValue, long mostRecords = RecordKeys.MostRecords, TlsCertificate? identity = null)
    {
        var server = new TlsEcho(identity ?? _identity.Server, protocols, mostRecords, _cryptography);
        int hellos = 0;
        for (int turn = 0; turn < 6 && !(client.Shake() & server.IsAgreed); turn++)
        {
            foreach (byte[] bytes in client.Take().Chunk(piece))
                await server.SendAsync(bytes);
            byte[] answer = server.TakeAnswer();
            hellos += answer is [22, ..] ? 1 : 0;
            client.Receive(answer);
        }

        Assert.True(server.IsAgreed);
        await EchoesAsync(client, server, "from the client"u8.ToArray());
        return (server, hellos);
    }

    /// <summary>What the client writes comes back. Gives the bytes of the server.</summary>
    private static async Task<byte[]> EchoesAsync(OpenSslClient client, TlsEcho server, byte[] text)
    {
        client.Write(text);
        var answer = new List<byte>();
        for (byte[] sent = client.Take(); sent.Length > 0; sent = client.Take())
        {
            foreach (byte[] piece in sent.Chunk(10_000)) // the server waits for a client that does not take what it answers
            {
                await server.SendAsync(piece);
                answer.AddRange(server.TakeAnswer());
            }
        }

        client.Receive([.. answer]);
        Assert.Equal(text, client.Read());
        return [.. answer];
    }

    [Fact]
    public async Task A_client_and_the_server_agree()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        Assert.Equal(1, (await AgreeAsync(client)).Hellos);
    }

    /// <summary>However its bytes come, and in whatever records.</summary>
    [Fact]
    public async Task A_client_may_send_byte_after_byte()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, "secp521r1:" + _group);
        await AgreeAsync(client, piece: 1);
    }

    [Theory]
    [InlineData("http/1.1,h2", "h2")]
    [InlineData("http/1.1", "http/1.1")]
    [InlineData(null, "")]
    public async Task The_protocol_is_the_best_that_both_have(string? offered, string expected)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group, protocols: offered?.Split(','));
        (TlsEcho server, _) = await AgreeAsync(client, ["h2", "http/1.1"]);
        Assert.Equal((expected, expected), (client.Protocol, server.Protocol));
    }

    // ---- The records ---------------------------------------------------------------------------------------------

    /// <summary>Of any length: up to a record, a little more, and many of them.</summary>
    [Fact]
    public async Task Texts_of_any_length_come_and_go()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        (TlsEcho server, _) = await AgreeAsync(client);
        foreach (int length in (int[])[1, 100, 16_383, 16_384, 16_385, 32_768, 1_000_000])
            await EchoesAsync(client, server, RandomNumberGenerator.GetBytes(length));
    }

    /// <summary>RFC 9846, 4.7.3: the client goes on with new keys, and the server does when it is asked to.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_may_go_on_with_new_keys(bool asksServer)
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        (TlsEcho server, _) = await AgreeAsync(client);
        int without = (await EchoesAsync(client, server, "before"u8.ToArray())).Length;
        for (int i = 0; i < 5; i++)
        {
            client.UpdateKey(asksServer);
            const int Update = 5 + 5 + 1 + 16;
            Assert.Equal(without + (asksServer ? Update : 0), (await EchoesAsync(client, server, "behind"u8.ToArray())).Length);
            Assert.Equal(without, (await EchoesAsync(client, server, "behind"u8.ToArray())).Length);
        }
    }

    /// <summary>RFC 9846, 5.5: a key makes so many records, and the server takes the next by itself.</summary>
    [Fact]
    public async Task The_server_goes_on_with_a_new_key_when_one_is_worn()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        (TlsEcho server, _) = await AgreeAsync(client, mostRecords: 3);
        for (int i = 0; i < 20; i++)
            await EchoesAsync(client, server, [(byte)i]);
        await EchoesAsync(client, server, new byte[500_000]); // many of them in one text
    }

    /// <summary>RFC 9846, 4.7.1: a client goes on with its session, one after the other, and is asked for another key when it begins with one that the server does not take.</summary>
    [Fact]
    public async Task A_client_goes_on_with_its_session()
    {
        using var first = new OpenSslClient(_identity.CertificateFile, _group);
        await AgreeAsync(first);
        Assert.False(first.IsResumed);
        using var second = new OpenSslClient(_identity.CertificateFile, _group);
        second.Resume(first);
        await AgreeAsync(second);
        Assert.True(second.IsResumed);
        using var third = new OpenSslClient(_identity.CertificateFile, "secp521r1:" + _group);
        third.Resume(second);
        Assert.Equal(2, (await AgreeAsync(third)).Hellos);
        Assert.True(third.IsResumed);
    }

    /// <summary>The server has started again: the client does not know, and is served all the same.</summary>
    [Fact]
    public async Task A_session_of_before_is_none()
    {
        using var first = new OpenSslClient(_identity.CertificateFile, _group);
        await AgreeAsync(first);
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        client.Resume(first);
        await AgreeAsync(client, identity: _identity.ToCertificate());
        Assert.False(client.IsResumed);
    }

    /// <summary>RFC 9846, 6.1: each end says that it has nothing more to say.</summary>
    [Fact]
    public async Task Both_say_that_they_end()
    {
        using var client = new OpenSslClient(_identity.CertificateFile, _group);
        (TlsEcho server, _) = await AgreeAsync(client);
        client.End();
        await server.SendAsync(client.Take());
        Assert.True(server.Served.IsCompletedSuccessfully);
        client.Receive(server.TakeAnswer());
        Assert.Empty(client.Read());
        Assert.True(client.HasServerEnded);
    }
}
