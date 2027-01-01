using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// The library cleans the memory that it had, and not the registers of the processor: the last secret that it made is there still when it comes back. .NET puts them on the stack when it likes, and there nobody cleans
/// them. <c>ForgottenSecretsTests</c> looks for that in the memory, where it is by chance; this looks into the registers, where it is each time.
/// </summary>
[Collection(nameof(MemoryTests))]
public sealed unsafe class RegistersTests
{
    private static readonly ulong[] s_seen = new ulong[8];

    // Methods that have parameters, and are called as if they had none: what they are given is what was there
    private static readonly delegate*<void> s_seeVectors = (delegate*<void>)(delegate*<double, double, double, double, double, double, double, double, void>)&SeeVectors;
    private static readonly delegate*<void> s_seeNumbers = (delegate*<void>)(delegate*<ulong, ulong, ulong, ulong, void>)&SeeNumbers;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SeeVectors(double a, double b, double c, double d, double e, double f, double g, double h) => MemoryMarshal.Cast<double, ulong>([a, b, c, d, e, f, g, h]).CopyTo(s_seen);

    /// <summary>Four, for Windows has no more of them, and would show the stack for the others.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SeeNumbers(ulong a, ulong b, ulong c, ulong d) => new[] { a, b, c, d, 0UL, 0UL, 0UL, 0UL }.CopyTo(s_seen, 0);

    private static bool IsSeen(params ReadOnlySpan<byte[]> secrets)
    {
        foreach (byte[] secret in secrets)
        {
            for (int i = 0; i + sizeof(ulong) <= secret.Length; i++)
            {
                ulong part = MemoryMarshal.Read<ulong>(secret.AsSpan(i));
                if (part != 0 && s_seen.Contains(part))
                    return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Leave(double a, double b)
    {
    }

    [Fact]
    public void What_is_left_is_seen()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(16);
        (double first, double second) = (BitConverter.ToDouble(secret), BitConverter.ToDouble(secret, sizeof(double)));
        delegate*<void> see = s_seeVectors;
        Leave(first, second);
        see();
        Assert.True(IsSeen(secret));
        Leave(0, 0);
        see();
        Assert.False(IsSeen(secret));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_schedule")]
    private static extern ref byte[]? KeysOf(AesBlock block);

    public static TheoryData<string> All => ["HMAC", "HKDF-Extract", "HKDF-Expand", "HKDF-Expand, less than a hash", "HKDF-Expand, SHA-256", "ML-KEM-768", "ML-KEM-1024", "X25519", "a cipher", "a seal", "a seal of two", "an opening", "a block", "a block of a text"];

    [Theory]
    [MemberData(nameof(All))]
    public void No_call_leaves_a_secret_in_the_registers(string what)
    {
        TlsCryptography awsLc = UnderTest.AwsLc;
        using MLKem small = MLKem.GenerateKey(MLKemAlgorithm.MLKem768), large = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);
        byte[] secret = RandomNumberGenerator.GetBytes(48), key = RandomNumberGenerator.GetBytes(32), text = RandomNumberGenerator.GetBytes(48), into = new byte[48], less = new byte[what.EndsWith("SHA-256", StringComparison.Ordinal) ? 16 : 32], ciphertext = new byte[1568],
            nonce = new byte[TlsCipher.Nonce], sealedText = new byte[48], tag = new byte[TlsCipher.Tag], one = new byte[TlsBlock.Length], smallKey = small.ExportEncapsulationKey(), largeKey = large.ExportEncapsulationKey(), point = [9, .. new byte[31]];
        using var block = (AesBlock)awsLc.NewBlock(key);
        using TlsCipher cipher = awsLc.NewCipher(key);
        cipher.Seal(nonce, text, sealedText, tag, default);
        byte[] rounds = KeysOf(block)!; // of the cipher too: they are of the same key
        var kept = new List<IDisposable>();
        Action does = what switch
        {
            "HMAC" => () => awsLc.Hmac(HashAlgorithmName.SHA384, secret, text, into),
            "HKDF-Extract" => () => awsLc.Extract(HashAlgorithmName.SHA384, secret, text, into),
            "HKDF-Expand" => () => awsLc.Expand(HashAlgorithmName.SHA384, secret, text, into),
            "HKDF-Expand, less than a hash" => () => awsLc.Expand(HashAlgorithmName.SHA384, secret, text, less),
            "HKDF-Expand, SHA-256" => () => awsLc.Expand(HashAlgorithmName.SHA256, secret, text, less),
            "ML-KEM-768" => () => awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, smallKey, ciphertext, less),
            "ML-KEM-1024" => () => awsLc.TryEncapsulate(MLKemAlgorithm.MLKem1024, largeKey, ciphertext, less),
            "X25519" => () => awsLc.TryAgreeX25519(point, one, less),
            "a cipher" => () => kept.Add(awsLc.NewCipher(key)),
            "a seal" => () => cipher.Seal(nonce, text, sealedText, tag, default),
            "a seal of two" => () => cipher.SealTwo(nonce, text, tag.AsSpan(0, 1), new byte[48 + 1 + TlsCipher.Tag], default),
            "an opening" => () => cipher.TryOpen(nonce, sealedText, tag, into, default),
            "a block" => () => kept.Add(awsLc.NewBlock(key)),
            "a block of a text" => () => block.Encrypt(text.AsSpan(0, TlsBlock.Length), one),
            _ => throw new NotSupportedException(what),
        };
        if (what == "X25519")
            one = new byte[32];
        Look(does, secret, key, rounds, into, less);
        kept.ForEach(static k => k.Dispose());
    }

    private static void Look(Action does, params byte[][] secrets)
    {
        delegate*<void> seeVectors = s_seeVectors, seeNumbers = s_seeNumbers;
        for (int i = 0; i < 3; i++)
        {
            does();
            seeVectors();
            Assert.False(IsSeen(secrets), "It is in the registers of vectors.");
            does();
            seeNumbers();
            Assert.False(IsSeen(secrets), "It is in the registers of numbers.");
        }
    }

    public static TheoryData<string> OfDotNet => ["HMAC", "HKDF-Extract", "HKDF-Expand", "HKDF-Expand, less than a hash", "HKDF-Expand, SHA-256", "ML-KEM-768", "ML-KEM-1024", "X25519"];

    /// <summary>The same of what .NET calls for a server that is told nothing: OpenSSL leaves as much there, and so may Windows.</summary>
    [Theory]
    [MemberData(nameof(OfDotNet))]
    public void No_call_of_dot_NET_leaves_a_secret_in_the_registers(string what)
    {
        TlsCryptography system = TlsCryptography.OfSystem;
        Assert.SkipUnless(what[0] != 'M' || MLKem.IsSupported, "This system has no ML-KEM.");
        Assert.SkipUnless(what[0] != 'X' || system.Supports(TlsKeyExchanges.X25519), "X25519 comes with .NET 11.");
        byte[] secret = RandomNumberGenerator.GetBytes(48), text = RandomNumberGenerator.GetBytes(48), into = new byte[48], less = new byte[what.EndsWith("SHA-256", StringComparison.Ordinal) ? 16 : 32], share = new byte[32], point = [9, .. new byte[31]];
        Action does;
        if (what[0] == 'M')
        {
            MLKemAlgorithm algorithm = what == "ML-KEM-768" ? MLKemAlgorithm.MLKem768 : MLKemAlgorithm.MLKem1024;
            using MLKem key = MLKem.GenerateKey(algorithm);
            byte[] theirs = key.ExportEncapsulationKey(), ciphertext = new byte[algorithm.CiphertextSizeInBytes];
            does = () => system.TryEncapsulate(algorithm, theirs, ciphertext, less);
        }
        else
        {
            does = what switch
            {
                "HMAC" => () => system.Hmac(HashAlgorithmName.SHA384, secret, text, into),
                "HKDF-Extract" => () => system.Extract(HashAlgorithmName.SHA384, secret, text, into),
                "HKDF-Expand" => () => system.Expand(HashAlgorithmName.SHA384, secret, text, into),
                "HKDF-Expand, less than a hash" => () => system.Expand(HashAlgorithmName.SHA384, secret, text, less),
                "HKDF-Expand, SHA-256" => () => system.Expand(HashAlgorithmName.SHA256, secret, text, less),
                "X25519" => () => system.TryAgreeX25519(point, share, less),
                _ => throw new NotSupportedException(what),
            };
        }

        Look(does, secret, into, less);
    }

    /// <summary>A call that comes back while .NET collects its memory waits for that, and .NET puts the first registers aside meanwhile, on the stack.</summary>
    [Theory]
    [InlineData("HKDF-Expand")]
    [InlineData("HMAC")]
    public void No_call_leaves_a_secret_on_the_stack_when_it_has_to_wait(string what)
    {
        const int Collections = 200, Under = 4096 / sizeof(ulong);
        const ulong Other = 0x5A;
        TlsCryptography awsLc = UnderTest.AwsLc;
        byte[] secret = RandomNumberGenerator.GetBytes(48), text = RandomNumberGenerator.GetBytes(48), into = new byte[48];
        Action does = what == "HMAC" ? () => awsLc.Hmac(HashAlgorithmName.SHA384, secret, text, into) : () => awsLc.Expand(HashAlgorithmName.SHA384, secret, text, into);
        bool isOver = false;
        var collects = new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                GC.Collect(0);
                Thread.Sleep(1); // or the other would do nothing but wait
            }
        });
        int until = GC.CollectionCount(0) + Collections, left = 0, count = 0;
        collects.Start();
        while (GC.CollectionCount(0) < until)
        {
            BitConverter.TryWriteBytes(text, ++count); // another each time
            does();
            ulong here = 0, first = 0;
            ulong* stack = &here;
            // This is made to wait too, wherever it is, and all of its registers are then on the stack: they never have the secret, but in another form
            for (int i = 0; i < sizeof(ulong); i++)
                first |= (ulong)(byte)(into[i] ^ Other) << (8 * i);
            bool isThere = false;
            for (int i = 1; i < Under; i++)
                isThere |= (stack[-i] ^ (Other * 0x0101_0101_0101_0101)) == first;
            left += isThere ? 1 : 0; // however many registers had it
        }

        Volatile.Write(ref isOver, true);
        collects.Join();
        // At nearly each collection, or never: now and then one is of the signal that .NET stops a thread by, which is not the library's doing
        Assert.InRange(left, 0, Collections / 10);
    }
}
