using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>
/// What the TLS of a server is made of: a client has all of it or not. A server is given a profile with its certificate (<see cref="TlsCertificate"/>). One that has certificates of several agrees with each client
/// on the best that this one has: on <see cref="Strict"/> before <see cref="Web"/>, and on that before <see cref="Compatible"/>.
/// </summary>
public sealed class TlsProfile
{
    /// <summary>
    /// For services that one runs both ends of: <c>MLKEM1024</c>, a certificate of ML-DSA-87 and AES-256-GCM, which is the profile of the NSA (CNSA 2.0). What is asymmetric
    /// is post-quantum, and nothing else. No browser has it as it is installed, and no public authority gives such a certificate.
    /// </summary>
    public static TlsProfile Strict { get; } = new("strict", rank: 0, scheme: 0x0906, TlsGroup.MlKem1024);

    /// <summary>
    /// For browsers: <c>X25519MLKEM768</c>, whose secret holds as long as one of its two halves does, a certificate of ECDSA on the curve P-384, and AES-256-GCM. X25519 is not
    /// taken by itself: that refuses the browsers from before Chrome 131, Firefox 132 and Safari 26. It needs .NET 11.
    /// </summary>
    public static TlsProfile Web { get; } = new("web", rank: 1, scheme: 0x0503, TlsGroup.X25519MlKem768);

    /// <summary>
    /// For clients that have nothing better, and for a certificate of RSA that one is given: that key is of 2048 bits or more, and signs by RSA-PSS with SHA-256. The key exchange is <c>X25519MLKEM768</c> with every client
    /// that has it, and <c>X25519</c> by itself with the others: <b>what these say can be recorded today, and read once there is a quantum computer</b>. AES-256-GCM and TLS 1.3 are the same as elsewhere. It needs .NET 11.
    /// </summary>
    public static TlsProfile Compatible { get; } = new("compatible", rank: 2, scheme: 0x0804, TlsGroup.X25519MlKem768, TlsGroup.X25519);

    private TlsProfile(string name, int rank, ushort scheme, params TlsGroup[] groups) => (Name, Rank, Scheme, Groups) = (name, rank, scheme, groups);

    /// <summary>
    /// Whether connections can agree on it here by the algorithms of .NET: it needs OpenSSL 3.5 below, or an up-to-date Windows 11 or Server 2025, and all but <see cref="Strict"/> need .NET 11. Those of another library say so themselves
    /// (<see cref="TlsCryptography.Supports"/>).
    /// </summary>
    public bool IsSupported => TlsCryptography.DotNet.Supports(this);

    /// <summary>In the log.</summary>
    internal string Name { get; }

    /// <summary>The lower, the better: of those that a client has, it gets the first.</summary>
    internal int Rank { get; }

    /// <summary>That of a profile in a set of them.</summary>
    internal uint Bit => 1u << Rank;

    /// <summary>TLS_AES_256_GCM_SHA384, for all.</summary>
    internal const ushort Suite = 0x1302;

    /// <summary>The bytes of the keys of the suite.</summary>
    internal const int KeyLength = 32;

    internal static HashAlgorithmName Hash => HashAlgorithmName.SHA384;

    /// <summary>The key exchanges, the best first: a client that has it gets that one, and is asked for its key if it did not send it.</summary>
    internal TlsGroup[] Groups { get; }

    /// <summary>How the certificate signs, as TLS numbers it.</summary>
    internal ushort Scheme { get; }

    /// <summary>The bytes of a signature, at the most: those of ML-DSA-87. RSA would need a key of 37,000 bits for as many.</summary>
    internal const int MostSignature = 4627;
}
