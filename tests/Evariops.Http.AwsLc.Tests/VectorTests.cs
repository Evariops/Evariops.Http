using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>What others know to be right, and to be wrong: vectors of Wycheproof, of NIST and of the RFC. By .NET too, for then a mistake that is in how they are read here is seen.</summary>
public sealed class VectorTests
{
    private static TlsCryptography Of(bool isAwsLc) => isAwsLc ? UnderTest.AwsLc : TlsCryptography.OfSystem;

    /// <summary>Whether something is refused as what nobody should have asked for: it does not even come to the library.</summary>
    private static bool IsRefused(Action asks)
    {
        try
        {
            asks();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AES_GCM(bool isAwsLc)
    {
        TlsCryptography cryptography = Of(isAwsLc);
        await Wycheproof.TryAllAsync("aes_gcm", 316, one =>
        {
            byte[] key = one["key"], nonce = one["iv"], shown = one["aad"], text = one["msg"], sealedText = one["ct"], tag = one["tag"], made = new byte[text.Length], mark = new byte[TlsCipher.Tag], opened = new byte[text.Length];
            if (key.Length == 24 && isAwsLc)
                return IsRefused(() => cryptography.NewCipher(key)); // nothing here has such a key
            using TlsCipher cipher = cryptography.NewCipher(key);
            if (nonce.Length != TlsCipher.Nonce)
                return IsRefused(() => cipher.Seal(nonce, text, made, mark, shown)) && IsRefused(() => cipher.TryOpen(nonce, sealedText, tag, opened, shown));
            cipher.Seal(nonce, text, made, mark, shown);
            bool isOpen = cipher.TryOpen(nonce, sealedText, tag, opened, shown);
            return one.IsValid ? isOpen && opened.SequenceEqual(text) && made.SequenceEqual(sealedText) && mark.SequenceEqual(tag)
                : !isOpen && !opened.ContainsAnyExcept((byte)0) && !(made.SequenceEqual(sealedText) && mark.SequenceEqual(tag));
        });
    }

    [Theory]
    [InlineData("SHA256", 86, true)]
    [InlineData("SHA256", 86, false)]
    [InlineData("SHA384", 83, true)]
    [InlineData("SHA384", 83, false)]
    public async Task HKDF(string hash, int count, bool isAwsLc)
    {
        TlsCryptography cryptography = Of(isAwsLc);
        var name = new HashAlgorithmName(hash);
        await Wycheproof.TryAllAsync("hkdf_" + hash.ToLowerInvariant(), count, one =>
        {
            byte[] secret = new byte[hash == "SHA256" ? 32 : 48], made = new byte[one.Number("size")];
            cryptography.Extract(name, one["ikm"], one["salt"], secret);
            try
            {
                cryptography.Expand(name, secret, one["info"], made);
                return one.IsValid && made.SequenceEqual(one["okm"]);
            }
            catch (Exception e) when (e is ArgumentException or CryptographicException)
            {
                return !one.IsValid; // so much, it cannot make
            }
        });
    }

    [Theory]
    [InlineData("SHA256", true)]
    [InlineData("SHA256", false)]
    [InlineData("SHA384", true)]
    [InlineData("SHA384", false)]
    public async Task HMAC(string hash, bool isAwsLc)
    {
        TlsCryptography cryptography = Of(isAwsLc);
        await Wycheproof.TryAllAsync("hmac_" + hash.ToLowerInvariant(), 174, one =>
        {
            byte[] made = new byte[hash == "SHA256" ? 32 : 48], tag = one["tag"];
            cryptography.Hmac(new HashAlgorithmName(hash), one["key"], one["msg"], made);
            return made.AsSpan(0, tag.Length).SequenceEqual(tag) == one.IsValid; // some are the beginning alone
        });
    }

    /// <summary>The secret itself, by the function of the library: a server makes its own key each time, which no vector foresees.</summary>
    [Fact]
    public async Task X25519_makes_the_secret_that_is_known()
    {
        _ = UnderTest.AwsLc;
        await Wycheproof.TryAllAsync("x25519", 518, static one =>
        {
            byte[] secret = new byte[32];
            return Agree(secret, one["private"], one["public"]) != one.Has("ZeroSharedSecret") && secret.SequenceEqual(one["shared"]);
        });

        static unsafe bool Agree(byte[] secret, byte[] key, byte[] theirs)
        {
            fixed (byte* s = secret, k = key, t = theirs)
                return Native.X25519(s, k, t) == 1 || Errors.Forget();
        }
    }

    /// <summary>Whatever the key of the server, one that makes the same secret with any is refused, and no other, though some are odd.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task X25519_refuses_what_makes_no_secret(bool isAwsLc)
    {
        Assert.SkipUnless(isAwsLc || TlsKeyExchanges.X25519MLKem768.IsSupported, "X25519 comes with .NET 11.");
        TlsCryptography cryptography = Of(isAwsLc);
        await Wycheproof.TryAllAsync("x25519", 518, one => cryptography.TryAgreeX25519(one["public"], new byte[32], new byte[32]) != one.Has("ZeroSharedSecret"));
    }

    /// <summary>Keys that are none, among them those whose numbers are too large by one alone (FIPS 203, 7.2).</summary>
    [Theory]
    [InlineData(768, 265, true)]
    [InlineData(768, 265, false)]
    [InlineData(1024, 269, true)]
    [InlineData(1024, 269, false)]
    public async Task ML_KEM_refuses_what_is_no_key(int size, int count, bool isAwsLc)
    {
        TlsCryptography cryptography = Of(isAwsLc);
        MLKemAlgorithm algorithm = size == 768 ? MLKemAlgorithm.MLKem768 : MLKemAlgorithm.MLKem1024;
        await Wycheproof.TryAllAsync($"mlkem_{size}_encaps", count, one =>
        {
            byte[] key = one["ek"], ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[algorithm.SharedSecretSizeInBytes];
            bool isRight = key.Length == algorithm.EncapsulationKeySizeInBytes || isAwsLc; // that is looked at before .NET is asked (KeyExchange)
            return isRight ? cryptography.TryEncapsulate(algorithm, key, ciphertext, secret) == one.IsValid : !one.IsValid;
        });
    }

    /// <summary>The client of a key that is known finds the secret in what it is told.</summary>
    [Theory]
    [InlineData(768, true)]
    [InlineData(768, false)]
    [InlineData(1024, true)]
    [InlineData(1024, false)]
    public async Task ML_KEM_tells_a_client_its_secret(int size, bool isAwsLc)
    {
        TlsCryptography cryptography = Of(isAwsLc);
        MLKemAlgorithm algorithm = size == 768 ? MLKemAlgorithm.MLKem768 : MLKemAlgorithm.MLKem1024;
        await Wycheproof.TryAllAsync($"mlkem_{size}_keygen_seed", 100, one =>
        {
            using MLKem client = MLKem.ImportPrivateSeed(algorithm, one["seed"]);
            byte[] ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[algorithm.SharedSecretSizeInBytes];
            return client.ExportEncapsulationKey().SequenceEqual(one["ek"]) && cryptography.TryEncapsulate(algorithm, one["ek"], ciphertext, secret) && client.Decapsulate(ciphertext).SequenceEqual(secret);
        });
    }

    /// <summary>FIPS 197, C.1 and C.3, and NIST SP 800-38A, F.1.1 and F.1.5, as the tests of .NET have them too.</summary>
    [Theory]
    [InlineData("000102030405060708090A0B0C0D0E0F", "00112233445566778899AABBCCDDEEFF", "69C4E0D86A7B0430D8CDB78070B4C55A")]
    [InlineData("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F", "00112233445566778899AABBCCDDEEFF", "8EA2B7CA516745BFEAFC49904B496089")]
    [InlineData("2B7E151628AED2A6ABF7158809CF4F3C", "6BC1BEE22E409F96E93D7E117393172A", "3AD77BB40D7A3660A89ECAF32466EF97")]
    [InlineData("603DEB1015CA71BE2B73AEF0857D77811F352C073B6108D72D9810A30914DFF4", "6BC1BEE22E409F96E93D7E117393172A", "F3EED1BDB5D2A03C064B5A7E3DB181F8")]
    public void AES_of_a_block(string key, string text, string expected)
    {
        foreach (TlsCryptography cryptography in (TlsCryptography[])[UnderTest.AwsLc, TlsCryptography.OfSystem])
        {
            using TlsBlock block = cryptography.NewBlock(Convert.FromHexString(key));
            byte[] made = new byte[TlsBlock.Length];
            block.Encrypt(Convert.FromHexString(text), made);
            Assert.Equal(expected, Convert.ToHexString(made));
        }
    }

    /// <summary>RFC 5869, A.1 and A.3: the two halves, each by itself, which Wycheproof has together alone.</summary>
    [Theory]
    [InlineData("000102030405060708090A0B0C", "F0F1F2F3F4F5F6F7F8F9", "077709362C2E32DF0DDC3F0DC47BBA6390B6C73BB50F9C3122EC844AD7C2B3E5", "3CB25F25FAACD57A90434F64D0362F2A2D2D0A90CF1A5A4C5DB02D56ECC4C5BF34007208D5B887185865")]
    [InlineData("", "", "19EF24A32C717B167F33A91D6F648BDF96596776AFDB6377AC434C1C293CCB04", "8DA4E775A563C18F715F802A063C5A31B8A11F5C5EE1879EC3454E5F3C738D2D9D201395FAA4B61A96C8")]
    public void HKDF_step_by_step(string salt, string info, string secret, string expected)
    {
        foreach (TlsCryptography cryptography in (TlsCryptography[])[UnderTest.AwsLc, TlsCryptography.OfSystem])
        {
            byte[] extracted = new byte[32], made = new byte[42];
            cryptography.Extract(HashAlgorithmName.SHA256, Enumerable.Repeat((byte)0x0B, 22).ToArray(), Convert.FromHexString(salt), extracted);
            Assert.Equal(secret, Convert.ToHexString(extracted));
            cryptography.Expand(HashAlgorithmName.SHA256, extracted, Convert.FromHexString(info), made);
            Assert.Equal(expected, Convert.ToHexString(made));
        }
    }
}
