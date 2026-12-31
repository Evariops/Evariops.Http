using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>What AWS-LC does is what .NET does, call by call: what one makes, the other takes.</summary>
public sealed class SameAsDotNetTests
{
    private static TlsCryptography DotNet => TlsCryptography.OfSystem;

    private readonly TlsCryptography _awsLc = UnderTest.AwsLc;

    private static byte[] Random(int length) => RandomNumberGenerator.GetBytes(length);

    private delegate void Fills(TlsCryptography cryptography, Span<byte> into);

    private void AssertSame(int length, Fills fills)
    {
        byte[] ours = new byte[length], theirs = new byte[length];
        fills(_awsLc, ours);
        fills(DotNet, theirs);
        Assert.Equal(theirs, ours);
    }

    public static TheoryData<int, int> KeysAndLengths => new(from key in (int[])[16, 32] from length in (int[])[0, 1, 15, 16, 17, 255, 1200, 16384, 65_536, 1_000_003] select (key, length));

    [Theory]
    [MemberData(nameof(KeysAndLengths))]
    public void What_one_seals_the_other_opens(int key, int length)
    {
        byte[] secret = Random(key), nonce = Random(TlsCipher.Nonce), shown = Random(5), text = Random(length);
        foreach ((TlsCryptography seals, TlsCryptography opens) in ((TlsCryptography, TlsCryptography)[])[(_awsLc, DotNet), (DotNet, _awsLc)])
        {
            using TlsCipher ours = seals.NewCipher(secret), theirs = opens.NewCipher(secret);
            byte[] sealedText = new byte[length], tag = new byte[TlsCipher.Tag], opened = new byte[length], inPlace = [.. text];
            ours.Seal(nonce, text, sealedText, tag, shown);
            Assert.True(theirs.TryOpen(nonce, sealedText, tag, opened, shown));
            Assert.Equal(text, opened);
            ours.Seal(nonce, inPlace, inPlace, tag, shown);
            Assert.Equal(sealedText, inPlace);
            Assert.True(theirs.TryOpen(nonce, inPlace, tag, inPlace, shown));
            Assert.Equal(text, inPlace);
        }
    }

    /// <summary>A text whose end is elsewhere is sealed as if it were in one piece, wherever it is cut.</summary>
    [Theory]
    [MemberData(nameof(KeysAndLengths))]
    public void A_text_in_two_pieces_is_sealed_as_one(int key, int length)
    {
        byte[] secret = Random(key), nonce = Random(TlsCipher.Nonce), shown = Random(5), text = Random(length), expected = new byte[length + TlsCipher.Tag], got = new byte[length + TlsCipher.Tag];
        using TlsCipher ours = _awsLc.NewCipher(secret), theirs = DotNet.NewCipher(secret);
        Assert.True(ours.TakesTwo);
        theirs.Seal(nonce, text, expected.AsSpan(0, length), expected.AsSpan(length), shown);
        foreach (int end in (int[])[0, 1, 2, 10, 15, 16, 17, 31, 65])
        {
            if (end > length)
                break;
            foreach (TlsCipher cipher in (TlsCipher[])[ours, theirs])
            {
                got.AsSpan().Clear();
                cipher.SealTwo(nonce, text.AsSpan(0, length - end), text.AsSpan(length - end), got, shown);
                Assert.Equal(expected, got);
            }
        }
    }

    /// <summary>Whatever is changed, there is no text; and the next one is opened as if nothing had been.</summary>
    [Fact]
    public void What_was_changed_is_not_opened()
    {
        byte[] nonce = Random(TlsCipher.Nonce), shown = Random(5), text = Random(100), sealedText = new byte[100], tag = new byte[TlsCipher.Tag], into = new byte[100];
        using TlsCipher cipher = _awsLc.NewCipher(Random(32));
        cipher.Seal(nonce, text, sealedText, tag, shown);
        foreach (byte[] part in (byte[][])[nonce, shown, sealedText, tag])
        {
            part[^1] ^= 1;
            Assert.False(cipher.TryOpen(nonce, sealedText, tag, into, shown));
            part[^1] ^= 1;
            Assert.True(cipher.TryOpen(nonce, sealedText, tag, into, shown));
        }
    }

    /// <summary>The library is called with places in memory: none that is too short may come to it.</summary>
    [Fact]
    public void What_does_not_fit_is_not_written()
    {
        byte[] nonce = new byte[TlsCipher.Nonce], tag = new byte[TlsCipher.Tag], ten = new byte[10], nine = new byte[9], hash = new byte[47];
        using TlsCipher cipher = _awsLc.NewCipher(new byte[32]);
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.Seal(nonce, ten, nine, tag, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.Seal(nonce, ten, ten, tag.AsSpan(1), default));
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.Seal(nine, ten, ten, tag, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.TryOpen(nonce, ten, tag, nine, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.TryOpen(nonce, ten, nine, ten, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.NewCipher(new byte[24]));
        Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.Hmac(HashAlgorithmName.SHA384, ten, ten, hash));
        Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.Extract(HashAlgorithmName.SHA384, ten, ten, hash));
        Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, new byte[1184], new byte[1087], new byte[32]));
        Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.TryAgreeX25519(new byte[31], new byte[32], new byte[32]));
        using TlsHash all = _awsLc.NewHash(HashAlgorithmName.SHA384);
        Assert.Throws<ArgumentOutOfRangeException>(() => all.Current(hash));
        using TlsBlock block = _awsLc.NewBlock(new byte[32]);
        Assert.Throws<ArgumentOutOfRangeException>(() => block.Encrypt(nine, new byte[16]));
        Assert.Throws<ArgumentOutOfRangeException>(() => block.Encrypt(new byte[16], nine));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void A_block_is_the_same(int key)
    {
        byte[] secret = Random(key), from = Random(TlsBlock.Length);
        AssertSame(TlsBlock.Length, (cryptography, into) =>
        {
            using TlsBlock block = cryptography.NewBlock(secret);
            byte[] made = new byte[TlsBlock.Length];
            block.Encrypt(from, made);
            made.CopyTo(into);
        });
    }

    [Theory]
    [InlineData("SHA256", 32)]
    [InlineData("SHA384", 48)]
    public void Hashes_and_secrets_are_the_same(string name, int length)
    {
        var hash = new HashAlgorithmName(name);
        byte[] secret = Random(length), text = Random(300);
        AssertSame(length, (c, into) => c.Hmac(hash, secret, text, into));
        AssertSame(length, (c, into) => c.Extract(hash, secret, text, into));
        AssertSame(length, (c, into) => c.Extract(hash, secret, default, into));
        AssertSame(12, (c, into) => c.Expand(hash, secret, text, into));
        AssertSame(200, (c, into) => c.Expand(hash, secret, text, into));
        AssertSame(3 * length, (c, into) =>
        {
            using TlsHash all = c.NewHash(hash);
            all.Add(text.AsSpan(0, 100));
            all.Current(into);
            all.Add(text.AsSpan(100));
            all.Current(into[length..]);
            all.Restart();
            all.Add(text);
            all.Current(into[(2 * length)..]);
            Assert.Equal(into.Slice(length, length), into[(2 * length)..]);
        });
    }

    /// <summary>Of keys and of texts of nothing, and on both sides of a block of either hash: a longer key is hashed first.</summary>
    [Theory]
    [InlineData("SHA256", 32)]
    [InlineData("SHA384", 48)]
    public void Secrets_are_the_same_of_any_length(string name, int length)
    {
        var hash = new HashAlgorithmName(name);
        foreach (int key in (int[])[0, 1, 47, 48, 63, 64, 65, 127, 128, 129, 1000])
        {
            foreach (int text in (int[])[0, 1, 111, 112, 128, 5000])
            {
                byte[] secret = Random(key), said = Random(text);
                AssertSame(length, (c, into) => c.Hmac(hash, secret, said, into));
                AssertSame(length, (c, into) => c.Extract(hash, said, secret, into));
                if (key >= length) // .NET takes no shorter one, and nothing here has any
                    AssertSame(2 * length + 1, (c, into) => c.Expand(hash, secret, said, into));
            }
        }
    }

    /// <summary>Whatever the length, and however it comes: the blocks of the hash end anywhere among the pieces.</summary>
    [Theory]
    [InlineData("SHA256")]
    [InlineData("SHA384")]
    public void A_hash_is_the_same_in_any_pieces(string name)
    {
        var hash = new HashAlgorithmName(name);
        using TlsHash pieces = _awsLc.NewHash(hash);
        for (int length = 0; length < 400; length++)
        {
            byte[] text = Random(length), whole = CryptographicOperations.HashData(hash, text), made = new byte[whole.Length];
            pieces.Restart();
            for (int at = 0, next = 1; at < length; at += next, next = next * 3 % 71)
                pieces.Add(text.AsSpan(at, Math.Min(next, length - at)));
            pieces.Current(made);
            Assert.Equal(whole, made);
        }
    }

    [Theory]
    [InlineData(768)]
    [InlineData(1024)]
    public void A_client_has_the_secret_that_it_was_told(int size)
    {
        MLKemAlgorithm algorithm = size == 768 ? MLKemAlgorithm.MLKem768 : MLKemAlgorithm.MLKem1024;
        using MLKem client = MLKem.GenerateKey(algorithm);
        byte[] key = client.ExportEncapsulationKey(), ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[32];
        Assert.True(_awsLc.TryEncapsulate(algorithm, key, ciphertext, secret));
        Assert.Equal(client.Decapsulate(ciphertext), secret);

        (key[0], key[1]) = (0xFF, 0xFF); // a number that is none (FIPS 203, 7.2)
        Assert.False(_awsLc.TryEncapsulate(algorithm, key, ciphertext, secret));
        Assert.False(_awsLc.TryEncapsulate(algorithm, key.AsSpan(1), ciphertext, secret));
    }

    /// <summary>RFC 7748, 5.2: what comes of a point that is not a client's, and of the one whose secret everybody knows.</summary>
    [Fact]
    public void X25519_agrees_and_refuses_what_makes_no_secret()
    {
        byte[] ours = new byte[32], secret = new byte[32];
        Assert.False(_awsLc.TryAgreeX25519(new byte[32], ours, secret));
#if NET11_0_OR_GREATER
        using X25519DiffieHellman client = X25519DiffieHellman.GenerateKey();
        byte[] known = new byte[32];
        Assert.True(_awsLc.TryAgreeX25519(client.ExportPublicKey(), ours, secret));
        client.DeriveRawSecretAgreement(ours, known);
        Assert.Equal(known, secret);
#endif
    }

    /// <summary>By many threads at once, as a server does.</summary>
    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, "RSA-2048")]
    [InlineData(2, "RSA-3072")]
    [InlineData(2, "RSA-4096")]
    public void What_it_signs_is_of_the_certificate(int which, string? key)
    {
        TlsSignature kind = ((TlsSignature[])[TlsSignature.MLDsa87, TlsSignature.EcdsaP384, TlsSignature.Rsa])[which];
        using var identity = new TestIdentity(kind, key);
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(identity.CertificateFile);
        Parallel.For(0, 64, i =>
        {
            byte[] content = Random(130), signature = new byte[TlsSignature.Most];
            int length = identity.Server.Identity.Sign(_awsLc, content, signature);
#pragma warning disable SYSLIB5006 // it was experimental in .NET 10, and is not in .NET 11
            Assert.True(which == 0 ? certificate.GetMLDsaPublicKey()!.VerifyData(content, signature.AsSpan(0, length))
                : which == 2 ? certificate.GetRSAPublicKey()!.VerifyData(content, signature.AsSpan(0, length), HashAlgorithmName.SHA256, RSASignaturePadding.Pss)
                : certificate.GetECDsaPublicKey()!.VerifyData(content, signature.AsSpan(0, length), HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence));
#pragma warning restore SYSLIB5006
        });
    }

    [Fact]
    public void It_says_what_it_is()
    {
        Assert.Matches(@"^AWS-LC \d+\.\d+\.\d+$", AwsLcCryptography.Version);
        Assert.True(_awsLc.Supports(TlsKeyExchanges.MLKem1024 | TlsKeyExchanges.X25519MLKem768 | TlsKeyExchanges.X25519)); // with .NET 10 too
    }
}
