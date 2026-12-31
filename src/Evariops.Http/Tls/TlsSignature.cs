namespace Evariops.Http.Tls;

/// <summary>
/// How a server signs, to show that its certificate is its own: that is written in the certificate, by the key that it is of, and nobody has to say it. What clients agree on beside it, the key exchange, is another
/// matter (<see cref="TlsKeyExchanges"/>): TLS 1.3 has the one know nothing of the other.
/// </summary>
internal sealed class TlsSignature
{
    /// <summary>Post-quantum. No public authority gives such a certificate, and no browser takes it: it is for who runs both ends.</summary>
    public static TlsSignature MLDsa87 { get; } = new("ML-DSA-87", rank: 0, scheme: 0x0906);

    /// <summary>What public authorities give, and all browsers take: <c>ecdsa_secp384r1_sha384</c>.</summary>
    public static TlsSignature EcdsaP384 { get; } = new("ECDSA P-384", rank: 1, scheme: 0x0503);

    /// <summary>The same, of a key of <see cref="LeastRsa"/> bits or more: <c>rsa_pss_rsae_sha256</c>.</summary>
    public static TlsSignature Rsa { get; } = new("RSA", rank: 2, scheme: 0x0804);

    private TlsSignature(string name, int rank, ushort scheme) => (Name, Rank, Scheme) = (name, rank, scheme);

    public const int LeastRsa = 2048;

    /// <summary>The bytes of a signature, at the most: those of ML-DSA-87. RSA would need a key of 37,000 bits for as many.</summary>
    public const int Most = 4627;

    /// <summary>In the log.</summary>
    public string Name { get; }

    /// <summary>The lower, the better: a client gets the first of those that it takes, and that its host has (<see cref="TlsOffer.Find"/>).</summary>
    public int Rank { get; }

    /// <summary>That of a signature in a set of them.</summary>
    public uint Bit => 1u << Rank;

    /// <summary>As TLS numbers it.</summary>
    public ushort Scheme { get; }
}
