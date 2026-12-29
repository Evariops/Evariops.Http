using System.Net;
using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>What is wrong with a certificate is told when it is read, and what is missing below it when the server starts: never to a client first.</summary>
public sealed class TlsCertificateTests
{
    [Fact]
    public void A_certificate_is_of_the_strict_profile_unless_it_is_told_otherwise()
    {
        using TestIdentity strict = new(), web = new(TlsProfile.Web);
        Assert.Same(TlsProfile.Strict, new TlsCertificate(strict.CertificateFile, strict.KeyFile, offersHttp2: true).Profile);
        Assert.Same(TlsProfile.Web, new TlsCertificate(web.CertificateFile, web.KeyFile, offersHttp2: true, TlsProfile.Web).Profile);
        Assert.Throws<NotSupportedException>(() => new TlsCertificate(web.CertificateFile, web.KeyFile, offersHttp2: true));
        Assert.Throws<NotSupportedException>(() => new TlsCertificate(strict.CertificateFile, strict.KeyFile, offersHttp2: true, TlsProfile.Web));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_that_do_not_go_together_are_refused(bool isStrict)
    {
        TlsProfile profile = isStrict ? TlsProfile.Strict : TlsProfile.Web;
        using TestIdentity one = new(profile), other = new(profile);
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.CertificateFile, other.KeyFile, offersHttp2: true, profile));
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.KeyFile, one.KeyFile, offersHttp2: true, profile));
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.CertificateFile, one.CertificateFile, offersHttp2: true, profile));
        Assert.ThrowsAny<IOException>(() => new TlsCertificate(one.CertificateFile + "x", one.KeyFile, offersHttp2: true, profile));
    }

    /// <summary>The web profile, before .NET 11. The server listens to none of its other addresses.</summary>
    [Fact]
    public async Task A_server_does_not_start_with_a_profile_that_is_not_supported()
    {
        Assert.SkipWhen(TlsProfile.Web.IsSupported, "The web profile is supported here.");
        using var web = new TestIdentity(TlsProfile.Web);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        await using HttpServer server = new HttpServer(new Router()).Listen(any).Listen(any, web.ToCertificate());
        Assert.Contains(".NET 11", Assert.Throws<PlatformNotSupportedException>(server.Start).Message, StringComparison.Ordinal);
        Assert.Empty(server.Addresses);
    }
}
