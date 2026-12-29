using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>
/// What the TLS of a server is made of, one of each algorithm: a client has them all or not. A server is given a profile with its certificate
/// (<see cref="TlsCertificate"/>). One that has a certificate for each agrees on the strict one with every client that has it, and on the other with the rest.
/// </summary>
public sealed class TlsProfile
{
    /// <summary>
    /// For services that one runs both ends of: <c>MLKEM1024</c>, a certificate of ML-DSA-87 and AES-256-GCM, which is the profile of the NSA (CNSA 2.0). What is asymmetric
    /// is post-quantum, and nothing else. No browser has it as it is installed, and no public authority gives such a certificate.
    /// </summary>
    public static TlsProfile Strict { get; } = new(group: 0x0202, scheme: 0x0906, clientShare: 1568, serverShare: 1568, secret: 32);

    /// <summary>
    /// For browsers: <c>X25519MLKEM768</c>, whose secret holds as long as one of its two halves does, a certificate of ECDSA on the curve P-384, and AES-256-GCM. X25519 is not
    /// taken by itself: that refuses the browsers from before Chrome 131, Firefox 132 and Safari 26. It needs .NET 11.
    /// </summary>
    public static TlsProfile Web { get; } = new(group: 0x11EC, scheme: 0x0503, clientShare: 1184 + 32, serverShare: 1088 + 32, secret: 32 + 32);

    private TlsProfile(ushort group, ushort scheme, int clientShare, int serverShare, int secret) =>
        (Group, Scheme, ClientShare, ServerShare, SharedSecret) = (group, scheme, clientShare, serverShare, secret);

    /// <summary>Whether connections can agree on it here: it needs OpenSSL 3.5 below .NET, and <see cref="Web"/> needs .NET 11.</summary>
    public bool IsSupported => MLKem.IsSupported && (this == Strict ? MLDsa.IsSupported : HasX25519);

#if NET11_0_OR_GREATER
    private static bool HasX25519 => X25519DiffieHellman.IsSupported;
#else
    private static bool HasX25519 => false;
#endif

    /// <summary>TLS_AES_256_GCM_SHA384, for both.</summary>
    internal const ushort Suite = 0x1302;

    /// <summary>The bytes of the keys of the suite.</summary>
    internal const int KeyLength = 32;

    internal static HashAlgorithmName Hash => HashAlgorithmName.SHA384;

    /// <summary>The key exchange, and how the certificate signs, as they are numbered.</summary>
    internal ushort Group { get; }

    internal ushort Scheme { get; }

    /// <summary>The bytes of the key that a client sends, of what goes back, and of the secret that they make.</summary>
    internal int ClientShare { get; }

    internal int ServerShare { get; }

    internal int SharedSecret { get; }

    /// <summary>The most of these, and of a signature, that any profile has.</summary>
    internal const int MostServerShare = 1568, MostSharedSecret = 64, MostSignature = 4627;
}
