using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// What a server's TLS is made of, one of each: a client has it or not, and there is nothing weaker that it could be led to. The server is given one with its
/// certificate, and no client changes it.
/// </summary>
internal sealed class TlsProfile
{
    /// <summary>
    /// What is asymmetric is post-quantum, and nothing else: <c>MLKEM1024</c> and ML-DSA-87. With AES-256, it is the profile that the NSA has for what it
    /// protects (CNSA 2.0, draft-becker-cnsa2-tls-profile). No browser has it as it is installed.
    /// </summary>
    public static readonly TlsProfile Strict = new(group: 0x0202, scheme: 0x0906, clientShare: 1568, serverShare: 1568, secret: 32);

    /// <summary>
    /// What browsers have, until they have the other: <c>X25519MLKEM768</c> (RFC 10024), whose secret holds as long as one of its two halves does, and a
    /// certificate of the curve P-384, that public authorities give. X25519 is not taken by itself. It comes with .NET 11.
    /// </summary>
    public static readonly TlsProfile Web = new(group: 0x11EC, scheme: 0x0503, clientShare: 1184 + 32, serverShare: 1088 + 32, secret: 32 + 32);

    private TlsProfile(ushort group, ushort scheme, int clientShare, int serverShare, int secret) =>
        (Group, Scheme, ClientShare, ServerShare, SharedSecret) = (group, scheme, clientShare, serverShare, secret);

    /// <summary>TLS_AES_256_GCM_SHA384, for both.</summary>
    public const ushort Suite = 0x1302;

    /// <summary>The bytes of the hash of the suite.</summary>
    public const int HashLength = 48;

    public static HashAlgorithmName Hash => HashAlgorithmName.SHA384;

    /// <summary>The key exchange, and how the certificate signs, as they are numbered.</summary>
    public ushort Group { get; }

    public ushort Scheme { get; }

    /// <summary>The bytes of the key that a client sends, of what goes back, and of the secret that they make.</summary>
    public int ClientShare { get; }

    public int ServerShare { get; }

    public int SharedSecret { get; }

    /// <summary>The most of these, and of a signature, that any profile has.</summary>
    public const int MostServerShare = 1568, MostSharedSecret = 64, MostSignature = 4627;

    /// <summary>Whether the cryptography of .NET has all that it takes, here.</summary>
    public bool IsSupported => MLKem.IsSupported && (this == Strict ? MLDsa.IsSupported : HasX25519);

#if NET11_0_OR_GREATER
    private static bool HasX25519 => X25519DiffieHellman.IsSupported;
#else
    private static bool HasX25519 => false;
#endif
}
