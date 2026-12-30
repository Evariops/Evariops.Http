using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Http.Crypto.Bench;

/// <summary>A library that is wrong is fast for nothing: each has to agree with .NET, before any is measured.</summary>
internal static class Checks
{
    public static void Run(ICrypto one)
    {
        using var known = new DotNetCrypto();
        byte[] key = RandomNumberGenerator.GetBytes(ICipher.KeyLength), nonce = RandomNumberGenerator.GetBytes(ICipher.Nonce), shown = RandomNumberGenerator.GetBytes(5);
        foreach (int length in (int[])[0, 1, 15, 16, 17, 64, 1200, 16384])
        {
            Crosses(one, known, key, nonce, shown, length);
            Crosses(known, one, key, nonce, shown, length);
        }

        byte[] block = RandomNumberGenerator.GetBytes(IBlock.Length), ours = new byte[IBlock.Length], theirs = new byte[IBlock.Length];
        using (IBlock a = one.NewBlock(key), b = known.NewBlock(key))
        {
            a.Encrypt(block, ours);
            b.Encrypt(block, theirs);
        }

        Same(ours, theirs, "a block");
        byte[] secret = RandomNumberGenerator.GetBytes(IHash.Length), text = RandomNumberGenerator.GetBytes(300);
        Agree(one, known, "HMAC", (c, into) => c.Hmac(secret, text, into));
        Agree(one, known, "HKDF-Expand", (c, into) => c.Expand(secret, text, into));
        Agree(one, known, "HKDF-Expand, short", (c, into) => c.Expand(secret, text, into[..12]));
        Agree(one, known, "a hash on the way", (c, into) => Hashes(c, text, into, asksOnTheWay: true));
        Agree(one, known, "a hash", (c, into) => Hashes(c, text, into, asksOnTheWay: false));
        foreach (IDisposable kept in (IDisposable[])[one.NewCipher(key), one.NewBlock(key), one.NewHash()])
        {
            kept.Dispose();
            kept.Dispose(); // as the server may
        }

        Agree(one, known, "HKDF-Extract", (c, into) => c.Extract(secret, text, into));
        if (one is not IHandshakeCrypto whole)
            return;

        foreach (MLKemAlgorithm algorithm in (MLKemAlgorithm[])[MLKemAlgorithm.MLKem768, MLKemAlgorithm.MLKem1024])
        {
            using MLKem client = MLKem.GenerateKey(algorithm);
            byte[] ciphertext = new byte[algorithm.CiphertextSizeInBytes], shared = new byte[32];
            whole.Encapsulate(algorithm, client.ExportEncapsulationKey(), ciphertext, shared);
            Same(client.Decapsulate(ciphertext), shared, algorithm.Name);
        }

        using X25519DiffieHellman point = X25519DiffieHellman.GenerateKey();
        byte[] half = new byte[32], agreed = new byte[32], known2 = new byte[32];
        whole.AgreeX25519(point.ExportPublicKey(), half, agreed);
        point.DeriveRawSecretAgreement(half, known2);
        Same(known2, agreed, "X25519");

        byte[] signature = new byte[4627];
        using (ISigner signer = whole.NewSigner(Identity.Strict))
        {
            int length = signer.Sign(text, signature);
            Right(Identity.Strict.Certificate.GetMLDsaPublicKey()!.VerifyData(text, signature.AsSpan(0, length)), "ML-DSA-87");
        }

        using (ISigner signer = whole.NewSigner(Identity.Web))
        {
            int length = signer.Sign(text, signature);
            Right(Identity.Web.Certificate.GetECDsaPublicKey()!.VerifyData(text, signature.AsSpan(0, length), HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence), "ECDSA");
        }
    }

    /// <summary>What one seals, the other opens, and nothing that was changed.</summary>
    private static void Crosses(ICrypto seals, ICrypto opens, byte[] key, byte[] nonce, byte[] shown, int length)
    {
        byte[] text = RandomNumberGenerator.GetBytes(length), sealedText = [.. text], tag = new byte[ICipher.Tag];
        using ICipher ours = seals.NewCipher(key), theirs = opens.NewCipher(key);
        ours.Seal(nonce, text, sealedText, tag, shown);
        byte[] changed = [.. sealedText], opened = new byte[length];
        Right(theirs.TryOpen(nonce, sealedText, opened, tag, shown), $"{length} bytes, opened");
        Same(text, opened, $"{length} bytes, sealed and opened");
        ours.Seal(nonce, opened, opened, tag, shown);
        Same(sealedText, opened, $"{length} bytes, sealed where they lie");
        Right(theirs.TryOpen(nonce, opened, opened, tag, shown) && opened.AsSpan().SequenceEqual(text), $"{length} bytes, opened where they lie");
        tag[^1] ^= 1;
        Right(!theirs.TryOpen(nonce, changed, changed, tag, shown), $"{length} bytes, with a wrong tag");
    }

    private delegate void Fills(ICrypto crypto, Span<byte> into);

    private static void Agree(ICrypto one, ICrypto known, string what, Fills fill)
    {
        byte[] ours = new byte[IHash.Length], theirs = new byte[IHash.Length];
        fill(one, ours);
        fill(known, theirs);
        Same(theirs, ours, what);
    }

    private static void Hashes(ICrypto crypto, byte[] text, Span<byte> into, bool asksOnTheWay)
    {
        using IHash hash = crypto.NewHash();
        hash.Add(text.AsSpan(0, 100));
        if (asksOnTheWay)
            hash.Current(into);
        hash.Add(text.AsSpan(100));
        hash.Current(into);
    }

    private static void Same(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, string what) => Right(expected.SequenceEqual(actual), what);

    private static void Right(bool isRight, string what)
    {
        if (!isRight)
            throw new CryptographicException($"Not as .NET has it: {what}.");
    }
}
