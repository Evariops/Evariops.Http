using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// The library is given places in the memory, and nothing there says how far they go: whatever is asked of it, no byte is written that it was not given, what is given to be read stays as it was, and what cannot be
/// done is an exception, never the end of the process. After what Go tries on its own ciphers (crypto/internal/cryptotest).
/// </summary>
public sealed class MisuseTests
{
    private const int Around = 64;

    private readonly TlsCryptography _awsLc = UnderTest.AwsLc;

    private static byte[] Bytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private delegate void Writes(Span<byte> into);

    /// <summary>So many bytes are written, all of them, and none on either side.</summary>
    private static void AssertStaysIn(int length, Writes writes)
    {
        byte[] first = new byte[Around + length + Around], second = [.. Enumerable.Repeat((byte)0xAA, first.Length)];
        writes(first.AsSpan(Around, length));
        writes(second.AsSpan(Around, length));
        Assert.False(first.AsSpan(0, Around).ContainsAnyExcept((byte)0), "It wrote before.");
        Assert.False(first.AsSpan(Around + length).ContainsAnyExcept((byte)0), "It wrote behind.");
        Assert.False(second.AsSpan(0, Around).ContainsAnyExcept((byte)0xAA), "It wrote before.");
        Assert.False(second.AsSpan(Around + length).ContainsAnyExcept((byte)0xAA), "It wrote behind.");
    }

    [Fact]
    public void Nothing_is_written_beside_what_is_given()
    {
        byte[] key = Bytes(32), nonce = Bytes(TlsCipher.Nonce), shown = Bytes(13);
        using TlsCipher cipher = _awsLc.NewCipher(key);
        foreach (int length in (int[])[0, 1, 15, 16, 17, 31, 32, 33, 1200, 16_385])
        {
            byte[] text = Bytes(length), sealedText = new byte[length], tag = new byte[TlsCipher.Tag];
            AssertStaysIn(length, into => cipher.Seal(nonce, text, into, tag, shown));
            AssertStaysIn(TlsCipher.Tag, into => cipher.Seal(nonce, text, sealedText, into, shown));
            AssertStaysIn(length, into => Assert.True(cipher.TryOpen(nonce, sealedText, tag, into, shown)));
            tag[0] ^= 1;
            AssertStaysIn(length, into => Assert.False(cipher.TryOpen(nonce, sealedText, tag, into, shown)));
        }

        foreach ((HashAlgorithmName hash, int size) in ((HashAlgorithmName, int)[])[(HashAlgorithmName.SHA256, 32), (HashAlgorithmName.SHA384, 48)])
        {
            AssertStaysIn(size, into => _awsLc.Hmac(hash, key, shown, into));
            AssertStaysIn(size, into => _awsLc.Extract(hash, key, shown, into));
            foreach (int length in (int[])[1, size - 1, size, size + 1, 255 * size])
                AssertStaysIn(length, into => _awsLc.Expand(hash, key, shown, into));
            using TlsHash all = _awsLc.NewHash(hash);
            all.Add(shown);
            AssertStaysIn(size, all.Current);
        }

        foreach (MLKemAlgorithm algorithm in (MLKemAlgorithm[])[MLKemAlgorithm.MLKem768, MLKemAlgorithm.MLKem1024])
        {
            using MLKem client = MLKem.GenerateKey(algorithm);
            byte[] theirs = client.ExportEncapsulationKey(), ciphertext = new byte[algorithm.CiphertextSizeInBytes], secret = new byte[32];
            AssertStaysIn(ciphertext.Length, into => Assert.True(_awsLc.TryEncapsulate(algorithm, theirs, into, secret)));
            AssertStaysIn(secret.Length, into => Assert.True(_awsLc.TryEncapsulate(algorithm, theirs, ciphertext, into)));
        }

        byte[] point = new byte[32], agreed = new byte[32];
        point[0] = 9;
        AssertStaysIn(32, into => Assert.True(_awsLc.TryAgreeX25519(point, into, agreed)));
        AssertStaysIn(32, into => Assert.True(_awsLc.TryAgreeX25519(point, agreed, into)));
    }

    /// <summary>The keys of a block are in an array of ours, whose size is that of a structure of the library.</summary>
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public unsafe void The_keys_of_a_block_have_the_room_that_they_take(int length)
    {
        AssertStaysIn(AesBlock.ScheduleLength, into =>
        {
            fixed (byte* k = Bytes(length), i = into)
                Assert.Equal(0, Native.AES_set_encrypt_key(k, (uint)length * 8, i));
        });
    }

    [Fact]
    public void What_is_read_stays_as_it_was()
    {
        byte[] key = Bytes(32), nonce = Bytes(TlsCipher.Nonce), shown = Bytes(13), text = Bytes(1000), sealedText = new byte[1000], tag = new byte[TlsCipher.Tag], opened = new byte[1000], block = Bytes(16), secret = new byte[32], ours = new byte[32];
        using MLKem client = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        byte[] theirs = client.ExportEncapsulationKey(), point = [9, .. new byte[31]];
        byte[][] read = [key, nonce, shown, text, block, theirs, point];
        byte[][] before = [.. read.Select(static r => r.ToArray())];
        using TlsCipher cipher = _awsLc.NewCipher(key);
        cipher.Seal(nonce, text, sealedText, tag, shown);
        byte[] sealedBefore = [.. sealedText], tagBefore = [.. tag];
        Assert.True(cipher.TryOpen(nonce, sealedText, tag, opened, shown));
        using TlsBlock one = _awsLc.NewBlock(key);
        one.Encrypt(block, new byte[16]);
        _awsLc.Hmac(HashAlgorithmName.SHA384, key, text, new byte[48]);
        _awsLc.Extract(HashAlgorithmName.SHA384, key, text, new byte[48]);
        _awsLc.Expand(HashAlgorithmName.SHA384, key, text, new byte[48]);
        Assert.True(_awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, theirs, new byte[1088], secret));
        Assert.True(_awsLc.TryAgreeX25519(point, ours, secret));
        Assert.Equal(before, read);
        Assert.Equal(sealedBefore, sealedText);
        Assert.Equal(tagBefore, tag);
    }

    /// <summary>It may be sealed and opened where it lies (<see cref="SameAsDotNetTests"/>), and not half over itself: it would read what it has just written.</summary>
    [Fact]
    public void A_text_does_not_go_half_over_itself()
    {
        byte[] nonce = Bytes(TlsCipher.Nonce), tag = new byte[TlsCipher.Tag], all = Bytes(200);
        using TlsCipher cipher = _awsLc.NewCipher(Bytes(32));
        foreach (int by in (int[])[1, 16, 99])
        {
            Assert.Throws<CryptographicException>(() => cipher.Seal(nonce, all.AsSpan(0, 100), all.AsSpan(by, 100), tag, default));
            Assert.Throws<CryptographicException>(() => cipher.Seal(nonce, all.AsSpan(by, 100), all.AsSpan(0, 100), tag, default));
            Assert.False(TryOpen(all.AsSpan(0, 100), all.AsSpan(by, 100)));
        }

        bool TryOpen(Span<byte> from, Span<byte> into) => cipher.TryOpen(nonce, from, tag, into, default);
    }

    /// <summary>Each bit of all that is shown, sealed or marked. Of what was changed, not a byte of the text is given.</summary>
    [Fact]
    public void Any_bit_that_was_changed_is_seen()
    {
        byte[] nonce = Bytes(TlsCipher.Nonce), shown = Bytes(5), text = Bytes(37), sealedText = new byte[text.Length], tag = new byte[TlsCipher.Tag];
        using TlsCipher cipher = _awsLc.NewCipher(Bytes(16));
        cipher.Seal(nonce, text, sealedText, tag, shown);
        foreach (byte[] part in (byte[][])[nonce, shown, sealedText, tag])
        {
            for (int bit = 0; bit < 8 * part.Length; bit++)
            {
                byte[] into = [.. Enumerable.Repeat((byte)0xAA, text.Length)];
                part[bit / 8] ^= (byte)(1 << (bit % 8));
                Assert.False(cipher.TryOpen(nonce, sealedText, tag, into, shown));
                Assert.False(into.AsSpan().ContainsAnyExcept((byte)0));
                part[bit / 8] ^= (byte)(1 << (bit % 8));
            }
        }

        Assert.True(cipher.TryOpen(nonce, sealedText, tag, new byte[text.Length], shown));
    }

    public static TheoryData<string, string?> Keys => new() { { "strict", null }, { "web", null }, { "compatible", "RSA-2048" }, { "compatible", "RSA-3072" }, { "compatible", "RSA-4096" } };

    /// <summary>One that has no room for its signature is told so. With no room at all, the library would say how much it takes, and sign nothing.</summary>
    [Theory]
    [MemberData(nameof(Keys))]
    public void A_signature_has_room_or_is_not_made(string profile, string? key)
    {
        using var identity = new TestIdentity(((TlsProfile[])[TlsProfile.Strict, TlsProfile.Web, TlsProfile.Compatible]).Single(p => p.Name == profile), key);
        byte[] content = Bytes(130), room = new byte[TlsProfile.MostSignature + 2 * Around];
        int length = identity.Server.Identity.Sign(_awsLc, content, room.AsSpan(Around, TlsProfile.MostSignature));
        Assert.InRange(length, 90, TlsProfile.MostSignature);
        foreach (int less in (int[])[length / 2, 80, 1])
        {
            Array.Fill(room, (byte)0xAA);
            Assert.Throws<CryptographicException>(() => identity.Server.Identity.Sign(_awsLc, content, room.AsSpan(Around, less)));
            Assert.False(room.AsSpan(0, Around).ContainsAnyExcept((byte)0xAA));
            Assert.False(room.AsSpan(Around + less).ContainsAnyExcept((byte)0xAA));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => identity.Server.Identity.Sign(_awsLc, content, default));
        Assert.Equal(0u, Native.ERR_get_error());
    }

    [Fact]
    public void A_key_of_another_size_is_none()
    {
        foreach (int length in (int[])[0, 1, 15, 17, 24, 31, 33, 64])
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.NewCipher(new byte[length]));
            Assert.Throws<ArgumentOutOfRangeException>(() => _awsLc.NewBlock(new byte[length]));
        }

        Assert.Throws<NotSupportedException>(() => _awsLc.NewHash(HashAlgorithmName.MD5));
        Assert.Throws<NotSupportedException>(() => _awsLc.TryEncapsulate(MLKemAlgorithm.MLKem512, new byte[800], new byte[768], new byte[32]));
    }

    /// <summary>What a client brings about is no error of the server: whoever asks next on the same thread, for something else, is not told of it.</summary>
    [Fact]
    public void What_was_refused_is_forgotten()
    {
        byte[] nonce = new byte[TlsCipher.Nonce], ten = new byte[10], tag = new byte[TlsCipher.Tag], secret = new byte[32], none = new byte[1184];
        Array.Fill(none, (byte)0xFF);
        using TlsCipher cipher = _awsLc.NewCipher(new byte[32]);
        AssertForgotten(() => Assert.False(cipher.TryOpen(nonce, ten, tag, new byte[10], default)));
        AssertForgotten(() => Assert.False(_awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, none, new byte[1088], secret)));
        AssertForgotten(() => Assert.False(_awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, none.AsSpan(1), new byte[1088], secret)));
        AssertForgotten(() => Assert.False(_awsLc.TryAgreeX25519(new byte[32], new byte[32], secret)));
        AssertForgotten(() => Assert.Throws<CryptographicException>(() => _awsLc.Expand(HashAlgorithmName.SHA256, secret, default, new byte[255 * 32 + 1])));

        static void AssertForgotten(Action asks)
        {
            Native.ERR_clear_error();
            asks();
            Assert.Equal(0u, Native.ERR_get_error());
        }
    }

    /// <summary>A connection that ends twice, or that something still uses: that is an exception, by which one connection ends, and not all of them with the process.</summary>
    [Fact]
    public void What_is_over_may_be_ended_again_and_is_of_no_use()
    {
        foreach (TlsCryptography cryptography in (TlsCryptography[])[_awsLc, TlsCryptography.DotNet])
        {
            TlsCipher cipher = cryptography.NewCipher(new byte[32]);
            TlsHash hash = cryptography.NewHash(HashAlgorithmName.SHA384);
            TlsBlock[] blocks = [cryptography.NewBlock(new byte[16]), cryptography.NewBlock(new byte[32])];
            foreach (IDisposable one in (IDisposable[])[cipher, hash, .. blocks])
            {
                one.Dispose();
                one.Dispose();
            }

            byte[] nonce = new byte[TlsCipher.Nonce], tag = new byte[TlsCipher.Tag];
            Assert.Throws<ObjectDisposedException>(() => cipher.Seal(nonce, default, default, tag, default));
            Assert.Throws<ObjectDisposedException>(() => cipher.TryOpen(nonce, default, tag, default, default));
            Assert.Throws<ObjectDisposedException>(() => hash.Add("more"u8));
            Assert.Throws<ObjectDisposedException>(() => hash.Current(new byte[48]));
            Assert.All(blocks, static block => Assert.Throws<ObjectDisposedException>(() => block.Encrypt(new byte[16], new byte[16])));
        }
    }
}
