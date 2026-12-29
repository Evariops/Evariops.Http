using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// What this TLS is made of, one of each: there is nothing to choose, and nothing weaker to be led to. It is the profile that the NSA has for what it protects
/// (CNSA 2.0, draft-becker-cnsa2-tls-profile): ML-KEM (FIPS 203) and ML-DSA (FIPS 204), that a quantum computer would not break, at their largest, and AES
/// with keys of 256 bits.
/// </summary>
internal static class TlsProfile
{
    /// <summary>TLS_AES_256_GCM_SHA384, MLKEM1024 and mldsa87, as they are numbered.</summary>
    public const ushort Suite = 0x1302, Group = 0x0202, Scheme = 0x0906;

    /// <summary>The hash of the suite, and its bytes.</summary>
    public const int HashLength = 48;

    public static HashAlgorithmName Hash => HashAlgorithmName.SHA384;

    public static MLKemAlgorithm KeyExchange => MLKemAlgorithm.MLKem1024;

    /// <summary>The bytes of the key that a client sends, of what goes back under it, and of the secret that this tells.</summary>
    public const int ClientShare = 1568, ServerShare = 1568, SharedSecret = 32;

    public static MLDsaAlgorithm Signature => MLDsaAlgorithm.MLDsa87;

    public const int SignatureLength = 4627;
}
