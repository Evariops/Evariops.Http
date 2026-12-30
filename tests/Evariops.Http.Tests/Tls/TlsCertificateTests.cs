using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

    /// <summary>All of them for the same versions of HTTP, else nobody could tell which one a client gets; and none that no client would get, for that is a mistake of who wrote it.</summary>
    [Fact]
    public void An_endpoint_has_certificates_that_clients_may_get()
    {
        using TestIdentity strict = new(), same = new(hosts: ["LOCALHOST"]), web = new(TlsProfile.Web), more = new(hosts: ["localhost", "a.example"]), star = new(hosts: ["*.example"]), none = new(hosts: []);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        var server = new HttpServer(new Router());
        server.Listen(any, web.ToCertificate(), strict.ToCertificate());
        server.Listen(any, none.ToCertificate(), strict.ToCertificate(), more.ToCertificate(), web.ToCertificate(), star.ToCertificate());
        Assert.Throws<ArgumentException>(() => server.Listen(any, strict.ToCertificate(), web.ToCertificate(), same.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, more.ToCertificate(), strict.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, strict.ToCertificate(), none.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, strict.ToCertificate(), web.ToCertificate(offersHttp2: false)));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, strict.ToCertificate(), null!));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, null!));
    }

    // ---- Renewing -----------------------------------------------------------------------------------------------

    /// <summary>What the server has is never less than what it had: files that are wrong change nothing, and say why.</summary>
    [Fact]
    public void Files_that_are_wrong_leave_the_certificate_as_it_is()
    {
        using TestIdentity one = new(), web = new(TlsProfile.Web);
        TlsCertificate certificate = one.ToCertificate();
        ServerIdentity before = certificate.Identity;
        (string text, string key) = one.Make();
        File.WriteAllText(one.CertificateFile, text);
        Assert.Throws<CryptographicException>(certificate.Renew); // its key is not there yet
        File.WriteAllText(one.CertificateFile, "");
        Assert.Throws<CryptographicException>(certificate.Renew);
        File.Delete(one.CertificateFile);
        Assert.Throws<FileNotFoundException>(certificate.Renew);
        File.Copy(web.CertificateFile, one.CertificateFile);
        File.Copy(web.KeyFile, one.KeyFile, overwrite: true);
        Assert.Throws<NotSupportedException>(certificate.Renew); // the profile stays
        Assert.Same(before, certificate.Identity);

        File.WriteAllText(one.CertificateFile, text);
        File.WriteAllText(one.KeyFile, key);
        certificate.Renew();
        Assert.NotSame(before, certificate.Identity);
        before = certificate.Identity;
        certificate.Renew();
        Assert.Same(before, certificate.Identity); // with its sessions: it is the same certificate
    }

    [Fact]
    public void A_certificate_tells_until_when_it_is_good()
    {
        using var one = new TestIdentity();
        TlsCertificate certificate = one.ToCertificate();
        using X509Certificate2 read = X509CertificateLoader.LoadCertificateFromFile(one.CertificateFile);
        Assert.Equal(read.NotAfter.ToUniversalTime(), certificate.NotAfter.UtcDateTime);
        Assert.InRange(certificate.NotAfter, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(25));
    }

    /// <summary>One file is written before the other. What has changed is read once nothing changes any more, and not between the two.</summary>
    [Fact]
    public void Files_are_read_once_they_are_left_alone()
    {
        using var one = new TestIdentity();
        TlsCertificate certificate = one.ToCertificate();
        ServerIdentity before = certificate.Identity;
        certificate.Follow();
        certificate.Follow();
        Assert.Same(before, certificate.Identity);

        (string text, string key) = one.Make();
        File.WriteAllText(one.CertificateFile, text);
        certificate.Follow(); // it has changed since the last look: somebody writes
        File.WriteAllText(one.KeyFile, key);
        certificate.Follow(); // and again
        Assert.Same(before, certificate.Identity);
        certificate.Follow();
        Assert.NotSame(before, certificate.Identity);
        before = certificate.Identity;
        certificate.Follow();
        Assert.Same(before, certificate.Identity);
    }

    /// <summary>It is told once for each change, with the file and until when there is time; and it is tried again all the same, for what was wrong may not be in the files.</summary>
    [Fact]
    public void Files_that_stay_wrong_are_told_once()
    {
        using var one = new TestIdentity();
        TlsCertificate certificate = one.ToCertificate();
        ServerIdentity before = certificate.Identity;
        (string text, string key) = one.Make();
        File.WriteAllText(one.CertificateFile, text);
        certificate.Follow();
        var told = Assert.Throws<CryptographicException>(certificate.Follow);
        Assert.Contains(one.CertificateFile, told.Message, StringComparison.Ordinal);
        Assert.IsType<CryptographicException>(told.InnerException);
        certificate.Follow();
        certificate.Follow();

        File.Delete(one.KeyFile);
        certificate.Follow();
        Assert.IsType<FileNotFoundException>(Assert.Throws<CryptographicException>(certificate.Follow).InnerException);
        certificate.Follow();
        Assert.Same(before, certificate.Identity);

        File.WriteAllText(one.KeyFile, key);
        certificate.Follow();
        certificate.Follow();
        Assert.NotSame(before, certificate.Identity);
    }

    /// <summary>As Kubernetes gives them: the names stay, and lead by a link that is put in the place of another to files that never change.</summary>
    [Fact]
    public void Links_are_followed()
    {
        using TestIdentity one = new(), other = new();
        string data = one.CertificateFile + ".data", certificateFile = one.CertificateFile + ".link", keyFile = one.KeyFile + ".link";
        Directory.CreateSymbolicLink(data, Path.GetDirectoryName(one.CertificateFile)!);
        File.CreateSymbolicLink(certificateFile, Path.Combine(data, "server.crt"));
        File.CreateSymbolicLink(keyFile, Path.Combine(data, "server.key"));
        var certificate = new TlsCertificate(certificateFile, keyFile, offersHttp2: true);
        Assert.Equal(one.Server.Identity.Message, certificate.Identity.Message);

        Directory.CreateSymbolicLink(data + ".next", Path.GetDirectoryName(other.CertificateFile)!);
        Directory.Delete(data); // the link, and not what it leads to
        Directory.Move(data + ".next", data);
        certificate.Follow();
        certificate.Follow();
        Assert.Equal(other.Server.Identity.Message, certificate.Identity.Message);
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
