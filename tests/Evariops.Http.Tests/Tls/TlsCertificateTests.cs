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

    /// <summary>One for each profile, and all of them for the same versions of HTTP: else, nobody could tell which one a client gets.</summary>
    [Fact]
    public void An_endpoint_has_a_certificate_for_each_profile()
    {
        using TestIdentity strict = new(), other = new(), web = new(TlsProfile.Web);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        var server = new HttpServer(new Router());
        server.Listen(any, web.ToCertificate(), strict.ToCertificate());
        Assert.Throws<ArgumentException>(() => server.Listen(any, strict.ToCertificate(), other.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, strict.ToCertificate(), web.ToCertificate(offersHttp2: false)));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, strict.ToCertificate(), null!));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, null!));
    }

    /// <summary>The web profile, before .NET 11, even beside the other: its clients would be refused, and nobody told. The server listens to none of its other addresses.</summary>
    [Fact]
    public async Task A_server_does_not_start_with_a_profile_that_is_not_supported()
    {
        Assert.SkipWhen(TlsProfile.Web.IsSupported, "The web profile is supported here.");
        using var web = new TestIdentity(TlsProfile.Web);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        using var strict = new TestIdentity();
        await using HttpServer server = new HttpServer(new Router()).Listen(any).Listen(any, strict.ToCertificate(), web.ToCertificate());
        Assert.Contains(".NET 11", Assert.Throws<PlatformNotSupportedException>(server.Start).Message, StringComparison.Ordinal);
        Assert.Empty(server.Addresses);
    }
}
