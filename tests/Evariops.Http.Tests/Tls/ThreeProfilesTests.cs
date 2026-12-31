using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>An endpoint that has a certificate of each profile: a client gets the best that it has, whatever it would rather have. One that trusts a certificate alone tells which it was.</summary>
public sealed class ThreeProfilesTests : IDisposable
{
    private const string All = "ecdsa_secp384r1_sha384:rsa_pss_rsae_sha256:mldsa87";

    private readonly TestIdentity _strict, _web, _compatible;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public ThreeProfilesTests()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsProfile.Strict) && UnderTest.Cryptography.Supports(TlsProfile.Compatible), "The cryptography below has not all of the profiles.");
        (_strict, _web, _compatible) = (new TestIdentity(), new TestIdentity(TlsProfile.Web), new TestIdentity(TlsProfile.Compatible));
    }

    public void Dispose()
    {
        _strict?.Dispose();
        _web?.Dispose();
        _compatible?.Dispose();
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
    [InlineData("X25519:X25519MLKEM768", All, 1, "X25519MLKEM768")]
    [InlineData("*X25519MLKEM768:*X25519", "rsa_pss_rsae_sha256", 2, "X25519MLKEM768")]
    [InlineData("X25519:P-256:P-384", All, 2, "X25519")]
    [InlineData("P-256:P-384", All, -1, null)]
    [InlineData("X25519", "ecdsa_secp384r1_sha384:mldsa87", -1, null)]                                    // the key exchange of one, and the signatures of the others
    public async Task A_client_gets_the_best_that_it_has(string groups, string schemes, int which, string? group)
    {
        TestIdentity[] all = [_strict, _web, _compatible];
        using var client = new OpenSslClient(all[Math.Max(which, 0)].CertificateFile, groups, schemes: schemes);
        Assert.Equal(which >= 0, await AgreeAsync(client, new TlsEcho([_compatible.Server, _strict.Server, _web.Server])));
        if (which >= 0)
            Assert.Equal(group, client.Group, ignoreCase: true);
    }

    /// <summary>One that has the better profile, and whose host has the lesser alone.</summary>
    [Fact]
    public async Task The_host_goes_before_the_profile()
    {
        using var old = new TestIdentity(TlsProfile.Compatible, hosts: ["old.example"]);
        using var client = new OpenSslClient(old.CertificateFile, "*X25519MLKEM768:*X25519:MLKEM1024", schemes: All, host: "old.example");
        Assert.True(await AgreeAsync(client, new TlsEcho([_strict.Server, _web.Server, old.Server])));
    }

    /// <summary>The client of .NET, that is told nothing but whom to trust, over both versions of HTTP.</summary>
    [Fact]
    public async Task An_application_is_served_by_a_certificate_of_RSA()
    {
        await using HttpServer server = new HttpServer(new HttpServerOptions { Cryptography = UnderTest.Cryptography }).MapGet("/", static x => x.Response.Text(x.IsHttps ? "https" : "http"))
            .Listen(new IPEndPoint(IPAddress.Loopback, 0), _compatible.ToCertificate());
        server.Start();
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true; // made for this run
        using var client = new HttpClient(handler) { DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://localhost:{server.Addresses[0].Port}/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.SendAsync(request, Cancelled);
            Assert.Equal((version, "https"), (response.Version, await response.Content.ReadAsStringAsync(Cancelled)));
        }
    }

    /// <summary>Over TLS, the version is agreed on beforehand: a client that did not ask for HTTP/2 does not speak it (RFC 9113, 3.2).</summary>
    [Fact]
    public async Task Over_TLS_nobody_begins_to_speak_HTTP2_unasked()
    {
        await using HttpServer server = new HttpServer(new HttpServerOptions { Cryptography = UnderTest.Cryptography }).Listen(new IPEndPoint(IPAddress.Loopback, 0), _compatible.ToCertificate());
        server.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await using var tls = new SslStream(client.GetStream(), false, static (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls13 }, Cancelled);
        await tls.WriteAsync("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(), Cancelled);
        var answer = new byte[12];
        await tls.ReadExactlyAsync(answer, Cancelled);
        Assert.Equal("HTTP/1.1 505", Encoding.ASCII.GetString(answer));
    }
}
