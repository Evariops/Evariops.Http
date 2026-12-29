using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>The certificate of an endpoint, and what its connections agree on with it: TLS 1.3, by the algorithms of a profile, and the protocols above it.</summary>
public sealed class TlsCertificate
{
    internal ServerIdentity Identity { get; }

    /// <summary>What clients may choose among, the best first.</summary>
    internal byte[][] Protocols { get; }

    /// <summary>The files, for what does its TLS itself: the QUIC of .NET.</summary>
    internal string CertificateFile { get; }

    internal string KeyFile { get; }

    /// <summary>Reads the certificate and its key.</summary>
    /// <param name="certificate">The file of the certificate and of those that vouch for it, in PEM.</param>
    /// <param name="key">The file of its private key, in PEM.</param>
    /// <param name="offersHttp2">Whether clients may choose HTTP/2 as well as HTTP/1.1.</param>
    /// <param name="profile">What clients are to have: <see cref="TlsProfile.Strict"/> unless it is told otherwise. The key of the certificate is of that profile.</param>
    /// <exception cref="CryptographicException">They are no certificate and no key, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is not of the profile.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography does not know such a key.</exception>
    public TlsCertificate(string certificate, string key, bool offersHttp2, TlsProfile? profile = null)
    {
        CertificateFile = certificate;
        KeyFile = key;
        Identity = new ServerIdentity(certificate, key, profile);
        Protocols = offersHttp2 ? ["h2"u8.ToArray(), "http/1.1"u8.ToArray()] : ["http/1.1"u8.ToArray()];
    }

    /// <summary>What clients are to have.</summary>
    public TlsProfile Profile => Identity.Profile;

    /// <summary>Whether connections of TCP can agree on it here.</summary>
    /// <exception cref="PlatformNotSupportedException">They cannot.</exception>
    internal void ThrowUnlessSupported()
    {
        if (!Profile.IsSupported)
            throw new PlatformNotSupportedException("The cryptography of .NET lacks what this profile of TLS takes: ML-KEM and ML-DSA come with OpenSSL 3.5, and X25519, for browsers, with .NET 11.");
    }
}
