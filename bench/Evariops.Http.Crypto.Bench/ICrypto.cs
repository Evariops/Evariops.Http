namespace Evariops.Http.Crypto.Bench;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>AES-256-GCM under one key. What goes in may lie where what comes out goes.</summary>
internal interface ICipher : IDisposable
{
    const int KeyLength = 32, Nonce = 12, Tag = 16;

    void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown);

    bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> shown);
}

/// <summary>AES-256 of one block, for the numbers of QUIC's packets.</summary>
internal interface IBlock : IDisposable
{
    const int Length = 16;

    void Encrypt(byte[] from, byte[] into);
}

/// <summary>SHA-384 of all that was said, that is asked for on the way.</summary>
internal interface IHash : IDisposable
{
    const int Length = 48;

    void Add(ReadOnlySpan<byte> bytes);

    void Current(Span<byte> into);
}

internal interface ISigner : IDisposable
{
    int Sign(ReadOnlySpan<byte> content, Span<byte> into);
}

/// <summary>What records and packets take, and the secrets behind them, by one library. Each thread has its own.</summary>
internal interface ICrypto : IDisposable
{
    ICipher NewCipher(ReadOnlySpan<byte> key);

    IBlock NewBlock(ReadOnlySpan<byte> key);

    IHash NewHash();

    void Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into);

    void Extract(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into);

    /// <summary>HKDF-Expand by SHA-384, of a hash at most: TLS never asks for more.</summary>
    void Expand(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into);
}

/// <summary>With what else a handshake takes.</summary>
internal interface IHandshakeCrypto : ICrypto
{
    void Encapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> key, Span<byte> ciphertext, Span<byte> secret);

    void AgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret);

    ISigner NewSigner(Identity identity);
}

/// <summary>A certificate that signs itself, of the key that a profile of the server has.</summary>
internal sealed class Identity
{
    /// <summary>For the strict profile: ML-DSA-87.</summary>
    public static Identity Strict { get; } = new(isStrict: true);

    /// <summary>For that of browsers: ECDSA on the curve P-384.</summary>
    public static Identity Web { get; } = new(isStrict: false);

    public bool IsStrict { get; }

    public X509Certificate2 Certificate { get; }

    /// <summary>The private key.</summary>
    public byte[] Pkcs8 { get; }

    private Identity(bool isStrict)
    {
        IsStrict = isStrict;
        CertificateRequest request;
        if (isStrict)
        {
#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not
            MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
            Pkcs8 = key.ExportPkcs8PrivateKey();
            request = new CertificateRequest(new X500DistinguishedName("CN=localhost"), key);
#pragma warning restore SYSLIB5006
        }
        else
        {
            ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            Pkcs8 = key.ExportPkcs8PrivateKey();
            request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA384);
        }

        Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
