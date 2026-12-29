using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// What the two ends make a secret of, that nobody between them can. Only what a quantum computer would not break is here: ML-KEM (FIPS 203) by itself, and
/// not beside a curve. Of its three sizes, the largest is the one that the clients who do so have in common, and that the NSA wants (CNSA 2.0).
/// </summary>
internal enum KeyGroup : ushort
{
    None = 0,
    MlKem1024 = 0x0202,
}

/// <summary>The server's side of a key exchange (draft-ietf-tls-mlkem), by the cryptography of .NET: the client sends a key, and a secret goes back under it.</summary>
internal static class KeyExchange
{
    private static readonly KeyGroup[] s_groups = [KeyGroup.MlKem1024];

    /// <summary>Those of the server, the best first.</summary>
    public static ReadOnlySpan<KeyGroup> Groups => s_groups;

    /// <summary>The bytes of what goes back at most, and of the secret always.</summary>
    public const int MostShare = 1568, Secret = 32;

    private static MLKemAlgorithm Of(KeyGroup group) => group switch
    {
        KeyGroup.MlKem1024 => MLKemAlgorithm.MLKem1024,
        _ => throw new InvalidOperationException($"{group} is not of the server's groups."),
    };

    /// <summary>Makes a secret for this connection alone, and what tells it to the client. Gives the bytes of that.</summary>
    /// <exception cref="TlsException">The client's is no key of that group.</exception>
    public static int Answer(KeyGroup group, ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        MLKemAlgorithm algorithm = Of(group);
        if (theirs.Length != algorithm.EncapsulationKeySizeInBytes || !IsKey(theirs[..^32]))
            throw new TlsException(TlsAlert.IllegalParameter, "The key of the client is none of its group.");
        using MLKem key = MLKem.ImportEncapsulationKey(algorithm, theirs);
        key.Encapsulate(ours[..algorithm.CiphertextSizeInBytes], secret[..Secret]);
        return algorithm.CiphertextSizeInBytes;
    }

    /// <summary>
    /// The check that a server is to do (FIPS 203, 7.2): the key is numbers of 12 bits below 3329, two in each three bytes. It is not left to the library
    /// below, whose word on it .NET does not give.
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
}
