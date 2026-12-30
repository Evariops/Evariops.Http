using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>
/// The server's side of a key exchange: the client sends a key of ML-KEM, and a secret goes back under it (draft-ietf-tls-mlkem). For browsers, an exchange by
/// X25519 is beside it, and the secret is of both (RFC 10024).
/// </summary>
internal static class KeyExchange
{
    private const int MlKem768Key = 1184, MlKem768Ciphertext = 1088, MlKemSecret = 32;

    /// <summary>Makes a secret for this connection alone, and what tells it to the client.</summary>
    /// <exception cref="TlsException">The client's is no key.</exception>
    public static void Answer(TlsCryptography cryptography, TlsProfile profile, ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        bool isKey = theirs.Length == profile.ClientShare && (profile == TlsProfile.Strict
            ? cryptography.TryEncapsulate(MLKemAlgorithm.MLKem1024, theirs, ours, secret)
            : cryptography.TryEncapsulate(MLKemAlgorithm.MLKem768, theirs[..MlKem768Key], ours[..MlKem768Ciphertext], secret[..MlKemSecret])
                && cryptography.TryAgreeX25519(theirs[MlKem768Key..], ours[MlKem768Ciphertext..], secret[MlKemSecret..]));
        if (!isKey)
            throw new TlsException(TlsAlert.IllegalParameter, "The key of the client is none.");
    }
}
