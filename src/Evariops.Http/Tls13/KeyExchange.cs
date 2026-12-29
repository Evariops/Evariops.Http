using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// The server's side of a key exchange: the client sends a key of ML-KEM, and a secret goes back under it (draft-ietf-tls-mlkem). For browsers, an exchange by
/// X25519 is beside it, and the secret is of both (RFC 10024).
/// </summary>
internal static class KeyExchange
{
    private const int Seed = 32, MlKem768Key = 1184, MlKem768Ciphertext = 1088, MlKemSecret = 32;

    /// <summary>Makes a secret for this connection alone, and what tells it to the client.</summary>
    /// <exception cref="TlsException">The client's is no key.</exception>
    public static void Answer(TlsProfile profile, ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        if (theirs.Length != profile.ClientShare)
            throw Wrong();
        if (profile == TlsProfile.Strict)
        {
            Encapsulate(MLKemAlgorithm.MLKem1024, theirs, ours, secret);
            return;
        }

        Encapsulate(MLKemAlgorithm.MLKem768, theirs[..MlKem768Key], ours[..MlKem768Ciphertext], secret[..MlKemSecret]);
        AnswerX25519(theirs[MlKem768Key..], ours[MlKem768Ciphertext..], secret[MlKemSecret..]);
    }

    private static TlsException Wrong() => new(TlsAlert.IllegalParameter, "The key of the client is none.");

    private static void Encapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        if (!IsKey(theirs[..^Seed]))
            throw Wrong();
        using MLKem key = MLKem.ImportEncapsulationKey(algorithm, theirs);
        key.Encapsulate(ours, secret);
    }

    /// <summary>
    /// The check that a server is to do (FIPS 203, 7.2): the key is numbers of 12 bits below 3329, two in each three bytes. The library below takes one that
    /// is not.
    /// </summary>
    private static bool IsKey(ReadOnlySpan<byte> numbers)
    {
        const int Modulus = 3329;
        for (; numbers.Length >= 3; numbers = numbers[3..])
        {
            int first = numbers[0] | ((numbers[1] & 0x0F) << 8), second = (numbers[1] >> 4) | (numbers[2] << 4);
            if (first >= Modulus || second >= Modulus)
                return false;
        }

        return true;
    }

#if NET11_0_OR_GREATER
    private static void AnswerX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        using X25519DiffieHellman key = X25519DiffieHellman.GenerateKey();
        key.ExportPublicKey(ours);
        try
        {
            key.DeriveRawSecretAgreement(theirs, secret);
        }
        catch (CryptographicException)
        {
            throw Wrong();
        }

        if (!secret.ContainsAnyExcept((byte)0))
            throw Wrong(); // a key that makes the same secret with any other (RFC 9846, 7.4.2)
    }
#else
    private static void AnswerX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret) => throw new PlatformNotSupportedException("X25519 comes with .NET 11.");
#endif
}
