using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>What is wrong with a certificate is told when it is read, and what is missing below it when the server starts: never to a client first.</summary>
public sealed class TlsCertificateTests
{
    /// <summary>How a server signs is written in its certificate: nobody has to say it, and so nobody says something else.</summary>
    [Fact]
    public void A_certificate_says_itself_how_it_signs()
    {
        foreach ((string key, TlsSignature its) in ((string, TlsSignature)[])[("ML-DSA-87", TlsSignature.MLDsa87), ("P-384", TlsSignature.EcdsaP384), ("RSA-2048", TlsSignature.Rsa), ("RSA-4096", TlsSignature.Rsa)])
        {
            using var identity = new TestIdentity(key: key);
            Assert.Same(its, identity.Server.Signature);
        }
    }

    /// <summary>Whoever has another, as Let's Encrypt gives them unless it is asked, is told which it is and which are taken.</summary>
    [Theory]
    [InlineData("P-256", "ECDSA on the curve")]
    [InlineData("P-521", "ECDSA on the curve")]
    [InlineData("RSA-1024", "RSA of 1024 bits")]
    [InlineData("ML-DSA-44", "this one is of")]
    [InlineData("ML-DSA-65", "this one is of")]
    public void A_key_of_another_kind_is_not_taken(string key, string what)
    {
        string why = Assert.Throws<NotSupportedException>(() => new TestIdentity(key: key)).Message;
        Assert.Contains(what, why, StringComparison.Ordinal);
        Assert.Contains("is of ML-DSA-87, of ECDSA on the curve P-384, or of RSA with 2048 bits or more", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_that_do_not_go_together_are_refused(bool isCnsa)
    {
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        using TestIdentity one = new(kind), other = new(kind);
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.CertificateFile, other.KeyFile));
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.KeyFile, one.KeyFile));
        Assert.ThrowsAny<CryptographicException>(() => new TlsCertificate(one.CertificateFile, one.CertificateFile));
        Assert.ThrowsAny<IOException>(() => new TlsCertificate(one.CertificateFile + "x", one.KeyFile));
    }

    /// <summary>All of them for the same versions of HTTP, else nobody could tell which one a client gets; and none that no client would get, for that is a mistake of who wrote it.</summary>
    [Fact]
    public void An_endpoint_has_certificates_that_clients_may_get()
    {
        using TestIdentity cnsa = new(), same = new(hosts: ["LOCALHOST"]), web = new(TlsSignature.EcdsaP384), more = new(hosts: ["localhost", "a.example"]), star = new(hosts: ["*.example"]), none = new(hosts: []);
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        const TlsKeyExchanges Any = TlsKeyExchanges.MLKem1024;
        var server = new HttpServer(new Router());
        server.Listen(any, Any, web.ToCertificate(), cnsa.ToCertificate());
        server.Listen(any, Any, none.ToCertificate(), cnsa.ToCertificate(), more.ToCertificate(), web.ToCertificate(), star.ToCertificate());
        Assert.Throws<ArgumentException>(() => server.Listen(any, Any, cnsa.ToCertificate(), web.ToCertificate(), same.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, Any, more.ToCertificate(), cnsa.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, Any, cnsa.ToCertificate(), none.ToCertificate()));
        Assert.Throws<ArgumentException>(() => server.Listen(any, Any, cnsa.ToCertificate(), web.ToCertificate(offersHttp2: false)));
        Assert.Throws<ArgumentException>(() => server.Listen(any, Any));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, Any, cnsa.ToCertificate(), null!));
        Assert.Throws<ArgumentNullException>(() => server.Listen(any, Any, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Listen(any, 0, cnsa.ToCertificate())); // no key exchange, and one that there is not
        Assert.Throws<ArgumentOutOfRangeException>(() => server.Listen(any, Any | (TlsKeyExchanges)8, cnsa.ToCertificate()));
    }

    // ---- Renewing -----------------------------------------------------------------------------------------------

    /// <summary>What the server has is never less than what it had: files that are wrong change nothing, and say why.</summary>
    [Fact]
    public void Files_that_are_wrong_leave_the_certificate_as_it_is()
    {
        using TestIdentity one = new(), web = new(TlsSignature.EcdsaP384);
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
        Assert.Throws<NotSupportedException>(certificate.Renew); // the kind stays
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
        Assert.False(certificate.Follow());
        Assert.ThrowsAny<CryptographicException>(() => certificate.Follow());
        Assert.False(certificate.Follow());
        Assert.False(certificate.Follow());

        File.Delete(one.KeyFile);
        certificate.Follow();
        Assert.Throws<FileNotFoundException>(() => certificate.Follow());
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
        var certificate = new TlsCertificate(certificateFile, keyFile);
        Assert.Equal(one.Server.Identity.Message, certificate.Identity.Message);

        Directory.CreateSymbolicLink(data + ".next", Path.GetDirectoryName(other.CertificateFile)!);
        Directory.Delete(data); // the link, and not what it leads to
        Directory.Move(data + ".next", data);
        certificate.Follow();
        certificate.Follow();
        Assert.Equal(other.Server.Identity.Message, certificate.Identity.Message);
    }

    /// <summary>X25519, before .NET 11, even beside another: some of the clients would be refused, and nobody told. The server listens to none of its other addresses.</summary>
    [Fact]
    public async Task A_server_does_not_start_with_a_key_exchange_that_is_not_to_be_had()
    {
        Assert.SkipWhen(TlsKeyExchanges.X25519MLKem768.IsSupported, "It is to be had here.");
        using TestIdentity web = new(TlsSignature.EcdsaP384), cnsa = new();
        var any = new IPEndPoint(IPAddress.Loopback, 0);
        await using HttpServer server = new HttpServer(new Router()).Listen(any).Listen(any, TlsKeyExchanges.MLKem1024 | TlsKeyExchanges.X25519MLKem768, cnsa.ToCertificate(), web.ToCertificate());
        string why = Assert.Throws<PlatformNotSupportedException>(server.Start).Message;
        Assert.Contains("X25519MLKEM768 is not to be had here", why, StringComparison.Ordinal);
        Assert.Contains(".NET 11", why, StringComparison.Ordinal);
        Assert.Empty(server.Addresses);
    }

    /// <summary>What is asked of several is asked of each, for a server is to have all that it names.</summary>
    [Fact]
    public void What_a_system_has_is_asked_of_each_key_exchange()
    {
        TlsKeyExchanges[] all = [TlsKeyExchanges.MLKem1024, TlsKeyExchanges.X25519MLKem768, TlsKeyExchanges.X25519];
        Assert.Equal(MLKem.IsSupported, TlsKeyExchanges.MLKem1024.IsSupported);
        Assert.Equal(Environment.Version.Major >= 11, TlsKeyExchanges.X25519.IsSupported);
        Assert.Equal(TlsKeyExchanges.MLKem1024.IsSupported && TlsKeyExchanges.X25519.IsSupported, TlsKeyExchanges.X25519MLKem768.IsSupported);
        Assert.Equal(Array.TrueForAll(all, static one => one.IsSupported), all.Aggregate(static (some, one) => some | one).IsSupported);
    }
}
