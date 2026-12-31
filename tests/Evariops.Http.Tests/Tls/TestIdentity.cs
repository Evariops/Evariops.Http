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

    public TlsCertificate Server { get; }

    /// <summary>What an endpoint is given.</summary>
    public TlsCertificate ToCertificate(bool offersHttp2 = true) => new(CertificateFile, KeyFile, offersHttp2);

    /// <summary>The key exchanges that its clients have most often, for a test that is of something else.</summary>
    public TlsKeyExchanges Exchanges => Server.Signature.Exchanges;

    /// <param name="signature">How the server signs, by ML-DSA-87 unless this says otherwise.</param>
    /// <param name="key">The key of the certificate, when it is to be another of its kind, or of none.</param>
    /// <param name="clock">What its sessions are timed by.</param>
    /// <param name="hosts">What the certificate is of, when it is not <c>localhost</c>.</param>
    public TestIdentity(TlsSignature? signature = null, string? key = null, TimeProvider? clock = null, string[]? hosts = null)
    {
        (_key, _hosts) = (key ?? (signature == TlsSignature.EcdsaP384 ? "P-384" : signature == TlsSignature.Rsa ? "RSA-2048" : "ML-DSA-87"), hosts ?? ["localhost"]);
        try
        {
            Replace();
            Server = new TlsCertificate(CertificateFile, KeyFile, offersHttp2: true, clock ?? TimeProvider.System);
        }
        catch
        {
            Directory.Delete(_directory, recursive: true);
            throw;
        }
    }

    private readonly string _key;
    private readonly string[] _hosts;
    private static int s_made;

    /// <summary>Another certificate of the same hosts, with its key, in PEM.</summary>
    public (string Certificate, string Key) Make()
    {
        using X509Certificate2 signed = Make(_key, $"CN=test {Interlocked.Increment(ref s_made)}", _hosts, out string pem);
        return (signed.ExportCertificatePem(), pem);
    }

    /// <summary>Puts another in the files, as who renews it does. Gives the certificate, for a client to trust.</summary>
    public string Replace()
    {
        (string certificate, string key) = Make();
        File.WriteAllText(CertificateFile, certificate);
        File.WriteAllText(KeyFile, key);
        return certificate;
    }

    /// <summary>A file beside the others, that goes with them.</summary>
    public string Write(string name, string text)
    {
        string file = Path.Combine(_directory, name);
        File.WriteAllText(file, text);
        return file;
    }

#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not
    private static X509Certificate2 Make(string of, string subject, string[] hosts, out string pem)
    {
        MLDsaAlgorithm? algorithm = of switch { "ML-DSA-44" => MLDsaAlgorithm.MLDsa44, "ML-DSA-65" => MLDsaAlgorithm.MLDsa65, "ML-DSA-87" => MLDsaAlgorithm.MLDsa87, _ => null };
        if (algorithm is not null)
        {
            using var key = MLDsa.GenerateKey(algorithm);
            pem = key.ExportPkcs8PrivateKeyPem();
            return Sign(new CertificateRequest(new X500DistinguishedName(subject), key), hosts);
        }

        if (of == "RSA")
        {
            using var key = RSA.Create(3072);
            pem = key.ExportPkcs8PrivateKeyPem();
            return Sign(new CertificateRequest(subject, key, HashAlgorithmName.SHA384, RSASignaturePadding.Pss), hosts);
        }

        if (of.StartsWith("RSA-", StringComparison.Ordinal)) // as public authorities sign them
        {
            using var key = RSA.Create(int.Parse(of.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture));
            pem = key.ExportPkcs8PrivateKeyPem();
            return Sign(new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), hosts);
        }

        using var point = ECDsa.Create(of switch { "P-256" => ECCurve.NamedCurves.nistP256, "P-384" => ECCurve.NamedCurves.nistP384, _ => ECCurve.NamedCurves.nistP521 });
        pem = point.ExportPkcs8PrivateKeyPem();
        return Sign(new CertificateRequest(subject, point, HashAlgorithmName.SHA384), hosts);
    }
#pragma warning restore SYSLIB5006

    private static X509Certificate2 Sign(CertificateRequest request, string[] hosts)
    {
        var names = new SubjectAlternativeNameBuilder();
        foreach (string host in hosts)
            names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public void Dispose()
    {
        Server.Identity.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
