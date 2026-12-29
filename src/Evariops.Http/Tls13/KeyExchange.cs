using System.Security.Cryptography;

namespace Evariops.Http.Tls13;

/// <summary>
/// The server's side of a key exchange (draft-ietf-tls-mlkem): the client sends a key, and a secret goes back under it. ML-KEM is by itself, and not beside a
/// curve. The largest of its sizes is the one that the clients who do so have in common.
/// </summary>
internal static class KeyExchange
{
    /// <summary>Makes a secret for this connection alone, and what tells it to the client.</summary>
    /// <exception cref="TlsException">The client's is no key.</exception>
    public static void Answer(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret)
    {
        const int Seed = 32;
        if (theirs.Length != TlsProfile.ClientShare || !IsKey(theirs[..^Seed]))
            throw new TlsException(TlsAlert.IllegalParameter, "The key of the client is none.");
        using MLKem key = MLKem.ImportEncapsulationKey(TlsProfile.KeyExchange, theirs);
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
}
