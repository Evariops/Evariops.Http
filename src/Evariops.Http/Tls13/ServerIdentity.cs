using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Tls13;

/// <summary>How a certificate signs (draft-ietf-tls-mldsa): by ML-DSA (FIPS 204), that a quantum computer would not forge, and by nothing else.</summary>
internal enum SignatureScheme : ushort
{
    None = 0,
    MlDsa44 = 0x0904,
    MlDsa65 = 0x0905,
    MlDsa87 = 0x0906,
}

/// <summary>Who the server is: its certificate with those that vouch for it, as clients are sent them, and the key that signs for it.</summary>
internal sealed class ServerIdentity : IDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentBag<MLDsa> _keys = []; // the same key, for one connection at a time each

    public SignatureScheme Scheme { get; }

    /// <summary>The bytes of a signature.</summary>
    public int SignatureLength { get; }

    /// <summary>The message that tells the certificates: the same for every connection.</summary>
    public byte[] Message { get; }

    /// <summary>Reads the certificate and its key.</summary>
    /// <param name="certificateFile">The certificate, then those that vouch for it, in PEM.</param>
    /// <param name="keyFile">Its private key, in PEM.</param>
    /// <exception cref="CryptographicException">They are not, or do not go together.</exception>
    /// <exception cref="NotSupportedException">The key is not of ML-DSA.</exception>
    /// <exception cref="PlatformNotSupportedException">The system's cryptography knows neither ML-DSA nor ML-KEM.</exception>
    public ServerIdentity(string certificateFile, string keyFile)
    {
        if (!MLDsa.IsSupported || !MLKem.IsSupported)
            throw new PlatformNotSupportedException("The cryptography of .NET has no ML-DSA nor ML-KEM here: on Linux, it takes OpenSSL 3.5 or later.");
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(certificateFile);
        try
        {
            using (MLDsa? key = PublicKeyOf(chain[0]))
            {
                Scheme = key?.Algorithm.Name switch
                {
                    "ML-DSA-44" => SignatureScheme.MlDsa44,
                    "ML-DSA-65" => SignatureScheme.MlDsa65,
                    "ML-DSA-87" => SignatureScheme.MlDsa87,
                    _ => throw new NotSupportedException("The certificate has a key that a quantum computer would break: only those of ML-DSA are taken."),
                };
                SignatureLength = key.Algorithm.SignatureSizeInBytes;
            }

            _certificate = X509Certificate2.CreateFromPemFile(certificateFile, keyFile);
            Message = Write(chain);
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

    public void Sign(ReadOnlySpan<byte> content, Span<byte> into)
    {
        if (!_keys.TryTake(out MLDsa? key))
            key = PrivateKeyOf(_certificate);
        key.SignData(content, into[..SignatureLength]);
        _keys.Add(key);
    }

    public void Dispose()
    {
        while (_keys.TryTake(out MLDsa? key))
            key.Dispose();
        _certificate.Dispose();
    }
}
