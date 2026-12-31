using System.Net;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>The certificate that a server makes for itself, for who writes an application.</summary>
public sealed class DevelopmentCertificateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evariops-development-" + Guid.NewGuid().ToString("N"));

    private string CertificateFile => Path.Combine(_directory, "localhost.crt");

    private string KeyFile => Path.Combine(_directory, "localhost.key");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private sealed class Later(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + by;
    }

    [Fact]
    public void It_is_of_this_machine_and_signs_for_nobody_else()
    {
        TlsCertificate made = TlsCertificate.ForDevelopment(_directory);
        Assert.Same(TlsSignature.EcdsaP384, made.Signature);
        Assert.InRange(made.NotAfter - DateTimeOffset.UtcNow, TimeSpan.FromDays(364), TimeSpan.FromDays(366));
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(CertificateFile);
        Assert.True(certificate.MatchesHostname("localhost"));
        Assert.True(certificate.MatchesHostname("127.0.0.1"));
        Assert.True(certificate.MatchesHostname("::1"));
        Assert.False(certificate.MatchesHostname("example.com"));
        Assert.False(certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.False(certificate.HasPrivateKey);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyFile));
    }

    /// <summary>Who trusts it does so once.</summary>
    [Fact]
    public void It_stays_the_same_until_a_month_before_its_end()
    {
        TlsCertificate.ForDevelopment(_directory);
        string first = File.ReadAllText(CertificateFile);
        TlsCertificate.ForDevelopment(_directory);
        DevelopmentCertificate.In(_directory, new Later(TimeSpan.FromDays(330)));
        Assert.Equal(first, File.ReadAllText(CertificateFile));
        TlsCertificate next = DevelopmentCertificate.In(_directory, new Later(TimeSpan.FromDays(340)));
        Assert.NotEqual(first, File.ReadAllText(CertificateFile));
        Assert.False(next.IsToBeRenewed());
    }

    [Fact]
    public void One_that_is_no_good_is_made_again()
    {
        foreach (Action spoil in (Action[])[() => File.Delete(KeyFile), () => File.WriteAllText(CertificateFile, "nothing"), () => File.WriteAllText(KeyFile, ""), () => File.Copy(CertificateFile, KeyFile, overwrite: true)])
        {
            TlsCertificate.ForDevelopment(_directory);
            string before = File.ReadAllText(CertificateFile);
            spoil();
            TlsCertificate.ForDevelopment(_directory);
            Assert.NotEqual(before, File.ReadAllText(CertificateFile));
        }
    }

    [Fact]
    public async Task Applications_that_begin_together_have_the_same()
    {
        DateTimeOffset[] ends = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => TlsCertificate.ForDevelopment(_directory).NotAfter, TestContext.Current.CancellationToken)));
        Assert.Single(ends.Distinct());
        Assert.Equal(["localhost.crt", "localhost.key", "localhost.lock"], Directory.GetFiles(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>A client that trusts that file, as curl does by <c>--cacert</c>, and that looks at the host.</summary>
    [Fact]
    public async Task A_client_that_trusts_it_is_served()
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of this.");
        await using HttpServer server = new HttpServer(new HttpServerOptions { Cryptography = UnderTest.Cryptography, Logger = null })
            .Listen(new IPEndPoint(IPAddress.Loopback, 0), TlsKeyExchanges.X25519MLKem768, TlsCertificate.ForDevelopment(_directory)).MapGet("/", static x => x.Response.Text("hello"u8));
        server.Start();
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            (string scheme, SocketsHttpHandler handler) = OpenSslStream.WebHandler(server.Addresses[0], CertificateFile, version);
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, scheme + "://localhost/") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal("hello", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
    }
}
