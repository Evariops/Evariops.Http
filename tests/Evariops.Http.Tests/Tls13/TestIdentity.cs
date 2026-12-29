using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls13;

namespace Evariops.Http.Tests.Tls13;

/// <summary>A certificate of ML-DSA-87 that signs itself, made for a run, in files as a server is given them.</summary>
internal sealed class TestIdentity : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-tls-").FullName;

    public string CertificateFile => Path.Combine(_directory, "server.crt");

    public string KeyFile => Path.Combine(_directory, "server.key");

    public ServerIdentity Server { get; }

    /// <summary>Whether the cryptography below has what a handshake takes.</summary>
    public static bool IsPossible => MLDsa.IsSupported && MLKem.IsSupported;

#pragma warning disable SYSLIB5006 // to make such certificates is still experimental, to use them is not
    public TestIdentity(MLDsaAlgorithm? algorithm = null)
    {
        using var key = MLDsa.GenerateKey(algorithm ?? MLDsaAlgorithm.MLDsa87);
        var request = new CertificateRequest("CN=localhost", key);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, 0, critical: true));
        using X509Certificate2 signed = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(CertificateFile, signed.ExportCertificatePem());
        File.WriteAllText(KeyFile, key.ExportPkcs8PrivateKeyPem());
        Server = new ServerIdentity(CertificateFile, KeyFile);
    }
#pragma warning restore SYSLIB5006

    public void Dispose()
    {
        Server.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}
