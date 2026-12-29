using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Tls;

/// <summary>Who the server is: its certificate with those that vouch for it, as clients are sent them, and the key that signs for it.</summary>
internal sealed class ServerIdentity : IDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentBag<IDisposable> _keys = []; // the same key, for one connection at a time each

    /// <summary>What its clients are to have.</summary>
    public TlsProfile Profile { get; }

    /// <summary>What its clients may go on with.</summary>
    public Sessions Sessions { get; }

    /// <summary>The message that tells the certificates: the same for every connection.</summary>
    public byte[] Message { get; }

    /// <summary>Reads the certificate and its key.</summary>
    /// <param name="certificateFile">The certificate, then those that vouch for it, in PEM.</param>
    /// <param name="keyFile">Its private key, in PEM.</param>
    /// <param name="profile">What its clients are to have: <see cref="TlsProfile.Strict"/> unless it is told otherwise. The certificate goes with it.</param>
    /// <param name="clock">What the sessions are timed by, when a test moves it.</param>
    /// <exception cref="CryptographicException">They are not, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is not of the profile.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography does not know such a key.</exception>
    public ServerIdentity(string certificateFile, string keyFile, TlsProfile? profile = null, TimeProvider? clock = null)
    {
        Sessions = new Sessions(clock ?? TimeProvider.System);
        Profile = profile ?? TlsProfile.Strict;
        if (Profile == TlsProfile.Strict && !MLDsa.IsSupported)
            throw new PlatformNotSupportedException("The system's cryptography does not know ML-DSA, which comes with OpenSSL 3.5.");
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(certificateFile);
        try
        {
            if (chain.Count == 0)
                throw new CryptographicException("The file of the certificate has none.");
            if (!IsOfProfile(chain[0]))
                throw new NotSupportedException(Profile == TlsProfile.Strict ? "The key of a certificate is of ML-DSA-87, and of nothing else." : "The key of a certificate for browsers is on the curve P-384.");
            _certificate = X509Certificate2.CreateFromPemFile(certificateFile, keyFile);
            Message = Write(chain);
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

#pragma warning disable SYSLIB5006 // these two were experimental in .NET 10, and are not in .NET 11
    private static MLDsa? PublicKeyOf(X509Certificate2 certificate) => certificate.GetMLDsaPublicKey();

    private static MLDsa PrivateKeyOf(X509Certificate2 certificate) => certificate.GetMLDsaPrivateKey()!;
#pragma warning restore SYSLIB5006

    private bool IsOfProfile(X509Certificate2 certificate)
    {
        const string P384 = "1.3.132.0.34";
        if (Profile == TlsProfile.Strict)
        {
            using MLDsa? key = PublicKeyOf(certificate);
            return key?.Algorithm == MLDsaAlgorithm.MLDsa87;
        }

        using ECDsa? point = certificate.GetECDsaPublicKey();
        return point?.ExportParameters(includePrivateParameters: false).Curve.Oid.Value == P384;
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

    /// <summary>Signs, and gives the bytes of the signature.</summary>
    public int Sign(ReadOnlySpan<byte> content, Span<byte> into)
    {
        if (!_keys.TryTake(out IDisposable? key))
            key = Profile == TlsProfile.Strict ? PrivateKeyOf(_certificate) : _certificate.GetECDsaPrivateKey()!;
        int length;
        if (key is MLDsa lattice)
        {
            length = lattice.Algorithm.SignatureSizeInBytes;
            lattice.SignData(content, into[..length]);
        }
        else if (!((ECDsa)key).TrySignData(content, into, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence, out length))
        {
            throw new CryptographicException("The certificate cannot sign.");
        }

        _keys.Add(key);
        return length;
    }

    public void Dispose()
    {
        while (_keys.TryTake(out IDisposable? key))
            key.Dispose();
        _certificate.Dispose();
        Sessions.Dispose();
    }
}
