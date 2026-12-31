using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Evariops.Http.Tls;

/// <summary>How a certificate is of a host: the better, the later.</summary>
internal enum HostMatch
{
    None,

    /// <summary>By a star, that stands for the first label.</summary>
    Wildcard,

    Exact,
}

/// <summary>Who the server is: its certificate with those that vouch for it, as clients are sent them, and the key that signs for it.</summary>
internal sealed class ServerIdentity : IDisposable
{

    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentDictionary<TlsCryptography, TlsSigner> _signers = new(); // one for each that a server has, and they are one or two

    /// <summary>How it signs, which is by the key that the certificate is of.</summary>
    public TlsSignature Signature { get; }

    /// <summary>What its clients may go on with.</summary>
    public Sessions Sessions { get; }

    /// <summary>The message that tells the certificates: the same for every connection.</summary>
    public byte[] Message { get; }

    /// <summary>The hosts that the certificate is of, as it writes them (RFC 9525, 6.3): one that begins with a star is of all that have one label more.</summary>
    public byte[][] Hosts { get; }

    /// <summary>Until when the certificate is good.</summary>
    public DateTimeOffset NotAfter { get; }

    /// <summary>Since when.</summary>
    public DateTimeOffset NotBefore { get; }

    /// <param name="certificates">The certificate, then those that vouch for it, in PEM.</param>
    /// <param name="key">Its private key, in PEM.</param>
    /// <param name="before">How the certificate signed that this one takes the place of, or null: there was none. A certificate is renewed, and does not become another kind of one without a word.</param>
    /// <param name="clock">What the sessions are timed by.</param>
    /// <exception cref="CryptographicException">They are not, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is none that a server signs with here, or is of another kind than before.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography does not know such a key.</exception>
    public ServerIdentity(string certificates, string key, TlsSignature? before, TimeProvider clock)
    {
        Sessions = new Sessions(clock);
        var chain = new X509Certificate2Collection();
        chain.ImportFromPem(certificates);
        try
        {
            if (chain.Count == 0)
                throw new CryptographicException("The file of the certificate has none.");
            Signature = SignatureOf(chain[0]);
            if (before is not null && Signature != before)
                throw new NotSupportedException($"The certificate was of {before.Name}, and is of {Signature.Name} now: a server is told of that by starting again.");
            _certificate = X509Certificate2.CreateFromPem(certificates, key);
            Message = Write(chain);
            Hosts = HostsOf(_certificate);
            (NotBefore, NotAfter) = (_certificate.NotBefore, _certificate.NotAfter);
        }
        catch (ArgumentException e)
        {
            throw new CryptographicException("The certificate and the key do not go together.", e);
        }
        finally
        {
            foreach (X509Certificate2 one in chain)
                one.Dispose();
        }
    }

#pragma warning disable SYSLIB5006 // it was experimental in .NET 10, and is not in .NET 11
    private static MLDsa? PublicKeyOf(X509Certificate2 certificate) => certificate.GetMLDsaPublicKey();
#pragma warning restore SYSLIB5006

    /// <summary>How a certificate has its server sign: that is by its key, and there are three that are taken.</summary>
    private static TlsSignature SignatureOf(X509Certificate2 certificate)
    {
        const string MlDsa87 = "2.16.840.1.101.3.4.3.19", Ec = "1.2.840.10045.2.1", P384 = "1.3.132.0.34", Rsa = "1.2.840.113549.1.1.1"; // one of RSA for PSS alone has another name, and another scheme
        string? kind = certificate.PublicKey.Oid.Value, what = null;
        switch (kind)
        {
            case MlDsa87 when !MLDsa.IsSupported:
                throw new PlatformNotSupportedException("The system's cryptography does not know ML-DSA, which comes with OpenSSL 3.5, or with an up-to-date Windows 11 or Server 2025.");
            case MlDsa87:
                using (MLDsa? lattice = PublicKeyOf(certificate))
                {
                    if (lattice?.Algorithm == MLDsaAlgorithm.MLDsa87)
                        return TlsSignature.MLDsa87;
                }

                break;
            case Ec:
                using (ECDsa? point = certificate.GetECDsaPublicKey())
                {
                    Oid? curve = point?.ExportParameters(includePrivateParameters: false).Curve.Oid;
                    if (curve?.Value == P384)
                        return TlsSignature.EcdsaP384;
                    what = $"ECDSA on the curve {curve?.FriendlyName ?? curve?.Value}";
                }

                break;
            case Rsa:
                using (RSA? numbers = certificate.GetRSAPublicKey())
                {
                    if (numbers?.KeySize >= TlsSignature.LeastRsa)
                        return TlsSignature.Rsa;
                    what = $"RSA of {numbers?.KeySize} bits";
                }

                break;
        }

        throw new NotSupportedException($"The key of a certificate is of ML-DSA-87, of ECDSA on the curve P-384, or of RSA with {TlsSignature.LeastRsa} bits or more, and this one is of {what ?? certificate.PublicKey.Oid.FriendlyName ?? kind}.");
    }

    /// <summary>What it says of its subject elsewhere is no host: clients look here alone (RFC 9525, 2).</summary>
    private static byte[][] HostsOf(X509Certificate2 certificate) =>
        [.. certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(static e => e.EnumerateDnsNames()).Where(static n => n.Length > 0).Select(Encoding.ASCII.GetBytes)];

    /// <summary>How the certificate is of a host, which its client names or not.</summary>
    public HostMatch Matches(ReadOnlySpan<byte> host)
    {
        ReadOnlySpan<byte> above = host.IndexOf((byte)'.') is > 0 and var dot ? host[dot..] : default;
        HostMatch best = HostMatch.None;
        foreach (byte[] one in Hosts)
        {
            if (Ascii.EqualsIgnoreCase(one, host))
                return HostMatch.Exact;
            if (!above.IsEmpty && one[0] == '*' && Ascii.EqualsIgnoreCase(one.AsSpan(1), above))
                best = HostMatch.Wildcard;
        }

        return best;
    }

    private static byte[] Write(X509Certificate2Collection chain)
    {
        const int Header = 4, Context = 1, List = 3, Length = 3, Extensions = 2;
        int list = chain.Sum(static c => Length + c.RawDataMemory.Length + Extensions);
        var message = new byte[Header + Context + List + list];
        message[0] = HandshakeType.Certificate;
        WriteLength(message.AsSpan(1), message.Length - Header);
        WriteLength(message.AsSpan(Header + Context), list);
        int at = Header + Context + List;
        foreach (X509Certificate2 one in chain)
        {
            WriteLength(message.AsSpan(at), one.RawDataMemory.Length);
            one.RawDataMemory.Span.CopyTo(message.AsSpan(at + Length));
            at += Length + one.RawDataMemory.Length + Extensions;
        }

        return message;
    }

    private static void WriteLength(Span<byte> to, int length)
    {
        to[0] = (byte)(length >> 16);
        to[1] = (byte)(length >> 8);
        to[2] = (byte)length;
    }

    /// <summary>For tests: whether a connection was signed for by these algorithms.</summary>
    internal bool IsSignedBy(TlsCryptography cryptography) => _signers.ContainsKey(cryptography);

    /// <summary>Signs by whose algorithms the server has, and gives the bytes of the signature.</summary>
    public int Sign(TlsCryptography cryptography, ReadOnlySpan<byte> content, Span<byte> into) =>
        _signers.GetOrAdd(cryptography, static (c, identity) => c.NewSigner(identity._certificate, identity.Signature), this).Sign(content, into);

    public void Dispose()
    {
        foreach (TlsSigner signer in _signers.Values)
            signer.Dispose();
        _certificate.Dispose();
        Sessions.Dispose();
    }
}
