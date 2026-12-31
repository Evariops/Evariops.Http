using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Tls;

/// <summary>A certificate of this machine alone, that signs itself, for who writes an application: made once, and kept for the next runs, so that whoever trusts it does so once.</summary>
internal static class DevelopmentCertificate
{
    private static readonly TimeSpan s_lasts = TimeSpan.FromDays(365), s_leastLeft = TimeSpan.FromDays(31); // a server tells of one that has a month left (TlsCertificate.IsToBeRenewed)

    /// <summary>Where they are, unless somebody says otherwise: <c>~/.local/share/Evariops.Http</c> on Linux, <c>%LocalAppData%\Evariops.Http</c> on Windows.</summary>
    public static string DefaultDirectory
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            return home.Length > 0 ? Path.Combine(home, "Evariops.Http") : throw new DirectoryNotFoundException("This account has no directory of its own to keep a certificate in: name one.");
        }
    }

    /// <summary>The certificate and its key, made if they are not there or are no good any more.</summary>
    public static TlsCertificate In(string directory, TimeProvider clock)
    {
        Directory.CreateDirectory(directory);
        string certificate = Path.Combine(directory, "localhost.crt"), key = Path.Combine(directory, "localhost.key");
        using FileStream alone = Lock(Path.Combine(directory, "localhost.lock")); // several applications may begin together, and the two files go together
        if (!IsGood(certificate, key, clock.GetUtcNow()))
            Make(certificate, key, clock.GetUtcNow());
        return new TlsCertificate(certificate, key, TlsProfile.Web, offersHttp2: true, clock);
    }

    private static FileStream Lock(string file)
    {
        const int Patience = 10; // seconds
        for (long began = Stopwatch.GetTimestamp(); ;)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(began).TotalSeconds < Patience)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static bool IsGood(string certificate, string key, DateTimeOffset now)
    {
        if (!File.Exists(certificate) || !File.Exists(key))
            return false;
        try
        {
            using X509Certificate2 one = X509Certificate2.CreateFromPemFile(certificate, key);
            return one.NotBefore <= now && one.NotAfter - now > s_leastLeft;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException) // half written, or of something else
        {
            return false;
        }
    }

    private static void Make(string certificateFile, string keyFile, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384); // as TlsProfile.Web has it
        var request = new CertificateRequest("CN=localhost, O=Evariops.Http development", key, HashAlgorithmName.SHA384);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, false, 0, critical: true)); // whoever has its key can be this machine, and nobody else
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false)); // for servers
        using X509Certificate2 certificate = request.CreateSelfSigned(now - TimeSpan.FromHours(1), now + s_lasts);
        Write(keyFile, key.ExportPkcs8PrivateKeyPem(), isSecret: true);
        Write(certificateFile, certificate.ExportCertificatePem(), isSecret: false);
    }

    private static void Write(string file, string text, bool isSecret)
    {
        File.Delete(file); // one that is there keeps who may read it
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (isSecret && !OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // on Windows, the directory of an account is its own already
        using var into = new StreamWriter(file, options);
        into.Write(text);
    }
}
