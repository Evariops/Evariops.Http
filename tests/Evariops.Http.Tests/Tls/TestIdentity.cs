using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>A certificate that signs itself, made for a run, in files as a server is given them.</summary>
internal sealed class TestIdentity : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-tls-").FullName;

    public string CertificateFile => Path.Combine(_directory, "server.crt");

    public string KeyFile => Path.Combine(_directory, "server.key");

    public ServerIdentity Server { get; }

    /// <summary>What an endpoint is given.</summary>
    public TlsCertificate ToCertificate(bool offersHttp2 = true) => new(CertificateFile, KeyFile, offersHttp2, Server.Profile);

    /// <param name="profile">What the server is told, or null: nothing.</param>
    /// <param name="key">The key of the certificate, when it is not that of the profile.</param>
    /// <param name="clock">What its sessions are timed by.</param>
    public TestIdentity(TlsProfile? profile = null, string? key = null, TimeProvider? clock = null)
    {
        try
        {
            using X509Certificate2 signed = Make(key ?? (profile == TlsProfile.Web ? "P-384" : "ML-DSA-87"), out string pem);
            File.WriteAllText(CertificateFile, signed.ExportCertificatePem());
            File.WriteAllText(KeyFile, pem);
            Server = new ServerIdentity(CertificateFile, KeyFile, profile, clock);
        }
        catch
        {
            Directory.Delete(_directory, recursive: true);
            throw;
        }
    }

#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not
    private static X509Certificate2 Make(string of, out string pem)
    {
        MLDsaAlgorithm? algorithm = of switch { "ML-DSA-44" => MLDsaAlgorithm.MLDsa44, "ML-DSA-65" => MLDsaAlgorithm.MLDsa65, "ML-DSA-87" => MLDsaAlgorithm.MLDsa87, _ => null };
        if (algorithm is not null)
        {
            using var key = MLDsa.GenerateKey(algorithm);
            pem = key.ExportPkcs8PrivateKeyPem();
            return Sign(new CertificateRequest("CN=localhost", key));
        }

        if (of == "RSA")
        {
            using var key = RSA.Create(3072);
            pem = key.ExportPkcs8PrivateKeyPem();
            return Sign(new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA384, RSASignaturePadding.Pss));
        }

        using var point = ECDsa.Create(of switch { "P-256" => ECCurve.NamedCurves.nistP256, "P-384" => ECCurve.NamedCurves.nistP384, _ => ECCurve.NamedCurves.nistP521 });
        pem = point.ExportPkcs8PrivateKeyPem();
        return Sign(new CertificateRequest("CN=localhost", point, HashAlgorithmName.SHA384));
    }
#pragma warning restore SYSLIB5006

    private static X509Certificate2 Sign(CertificateRequest request)
    {
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public void Dispose()
    {
        Server.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
