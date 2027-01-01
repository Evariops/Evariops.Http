using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>An endpoint that has a certificate of each kind: a client gets the best key exchange that it has, and a certificate that it takes. One that trusts a certificate alone tells which it was.</summary>
public sealed class SeveralCertificatesTests : IDisposable
{
    private const string All = "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha256:mldsa87";

    private readonly TestIdentity _cnsa, _web, _rsa;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public SeveralCertificatesTests()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsSignature.MLDsa87) && UnderTest.Cryptography.Supports(TlsSignature.Rsa), "The cryptography below has not all of these.");
        (_cnsa, _web, _rsa) = (new TestIdentity(), new TestIdentity(TlsSignature.EcdsaP384), new TestIdentity(TlsSignature.Rsa));
    }

    public void Dispose()
    {
        _cnsa?.Dispose();
        _web?.Dispose();
        _rsa?.Dispose();
    }

    private static async Task<bool> AgreeAsync(OpenSslClient client, TlsEcho server)
    {
        for (int turn = 0; turn < 6 && !server.Served.IsCompleted && !(client.Shake() & server.IsAgreed); turn++)
        {
            await server.SendAsync(client.Take());
            if (!server.Served.IsCompleted)
                client.Receive(server.TakeAnswer());
        }

        return server.IsAgreed;
    }

    [Theory]
    [InlineData("*X25519:*X25519MLKEM768:*MLKEM1024", All, 0, "MLKEM1024")]
    [InlineData("X25519:MLKEM1024", All, 0, "MLKEM1024")]                                                 // it is asked for the key
    [InlineData("*X25519MLKEM768:*X25519", "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha256", 1, "X25519MLKEM768")] // a browser of today
    [InlineData("X25519:X25519MLKEM768", All, 1, "X25519MLKEM768")]                                       // curl on OpenSSL 3.5: it says that it takes ML-DSA, and trusts nobody who gives it
    [InlineData("X25519MLKEM768", "mldsa87", 0, "X25519MLKEM768")]                                        // and one that takes nothing else
    [InlineData("MLKEM1024", "ecdsa_secp384r1_sha384", 1, "MLKEM1024")]
    [InlineData("MLKEM1024", "rsa_pss_rsae_sha256", 2, "MLKEM1024")]
    [InlineData("*X25519MLKEM768:*X25519", "rsa_pss_rsae_sha256", 2, "X25519MLKEM768")]
    [InlineData("X25519:P-256:P-384", All, 1, "X25519")]
    [InlineData("X25519", "rsa_pss_rsae_sha256", 2, "X25519")]
    [InlineData("X25519", "ecdsa_secp384r1_sha384:mldsa87", 1, "X25519")]
    [InlineData("P-256:P-384", All, -1, null)]
    [InlineData("X25519", "ecdsa_secp256r1_sha256:ed25519", -1, null)]
    public async Task A_client_gets_the_best_that_it_has(string groups, string schemes, int which, string? group)
    {
        TestIdentity[] all = [_cnsa, _web, _rsa];
        using var client = new OpenSslClient(all[Math.Max(which, 0)].CertificateFile, groups, schemes: schemes);
        Assert.Equal(which >= 0, await AgreeAsync(client, new TlsEcho([_rsa.Server, _cnsa.Server, _web.Server])));
        if (which >= 0)
            Assert.Equal(group, client.Group, ignoreCase: true);
    }

    /// <summary>One that could have better, and whose host has a certificate of RSA alone.</summary>
    [Fact]
    public async Task The_host_goes_before_the_signature()
    {
        using var old = new TestIdentity(TlsSignature.Rsa, hosts: ["old.example"]);
        using var client = new OpenSslClient(old.CertificateFile, "*X25519MLKEM768:*X25519:MLKEM1024", schemes: All, host: "old.example");
        Assert.True(await AgreeAsync(client, new TlsEcho([_cnsa.Server, _web.Server, old.Server])));
    }

    /// <summary>What the client of .NET has: on Windows that is what the system speaks, and it may not know ML-KEM yet.</summary>
    private static TlsKeyExchanges OfDotNet => TlsSignature.Rsa.Exchanges | (OperatingSystem.IsWindows() ? TlsKeyExchanges.X25519 : default);

    private readonly Logbook _book = new();

    /// <summary>What fails is told by the server. On Windows the client is the system's, which an administrator sets: one that has no key exchange of these is refused, as it is to be.</summary>
    private async Task<T> AgreesAsync<T>(Func<Task<T>> does)
    {
        try
        {
            return await does();
        }
        catch (Exception e) when (e is System.Security.Authentication.AuthenticationException or HttpRequestException)
        {
            string said = string.Join(" / ", _book.Lines.Select(static l => l.Message));
            Assert.SkipWhen(OperatingSystem.IsWindows() && said.Contains("has no key exchange that the server takes", StringComparison.Ordinal), "This system's client has neither ML-KEM nor X25519.");
            throw new InvalidOperationException($"The server says: {said}", e);
        }
    }

    /// <summary>The client of .NET, that is told nothing but whom to trust, over both versions of HTTP.</summary>
    [Fact]
    public async Task An_application_is_served_by_a_certificate_of_RSA()
    {
        await using HttpServer server = HttpServer.CreateBuilder().Listen("https://127.0.0.1:0").UseUsual(_rsa.ToCertificate()).UseKeyExchanges(OfDotNet).UseLogger(_book).Build().MapGet("/", static x => x.Response.Text(x.IsHttps ? "https" : "http"));
        server.Start();
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made for this run
        using var client = new HttpClient(handler) { DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://localhost:{server.Addresses[0].Port}/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await AgreesAsync(() => client.SendAsync(request, Cancelled));
            Assert.Equal((version, "https"), (response.Version, await response.Content.ReadAsStringAsync(Cancelled)));
        }
    }

    /// <summary>Over TLS, the version is agreed on beforehand: a client that did not ask for HTTP/2 does not speak it (RFC 9113, 3.2).</summary>
    [Fact]
    public async Task Over_TLS_nobody_begins_to_speak_HTTP2_unasked()
    {
        await using HttpServer server = HttpServer.CreateBuilder().Listen("https://127.0.0.1:0").UseUsual(_rsa.ToCertificate()).UseKeyExchanges(OfDotNet).UseLogger(_book).Build();
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await using var tls = new SslStream(client.GetStream(), false, static (_, _, _, _) => true);
        await AgreesAsync(async () =>
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls13 }, Cancelled);
            return true;
        });
        await tls.WriteAsync("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(), Cancelled);
        var answer = new byte[12];
        await tls.ReadExactlyAsync(answer, Cancelled);
        Assert.Equal("HTTP/1.1 505", Encoding.ASCII.GetString(answer));
    }
}
