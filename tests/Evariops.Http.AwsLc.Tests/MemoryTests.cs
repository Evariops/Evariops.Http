using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>One at a time, and nothing beside them: what others take of the memory meanwhile would be taken for theirs.</summary>
[CollectionDefinition(nameof(MemoryTests), DisableParallelization = true)]
public sealed class Alone;

/// <summary>What the library takes of the memory is not .NET's, and nothing gives it back but us: a few bytes for each connection, or for each that is refused, and a server ends after some days.</summary>
[Collection(nameof(MemoryTests))]
public sealed class MemoryTests
{
    /// <summary>struct mallinfo2 of glibc.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Account
    {
        public nuint Arena, Free, Small, Mapped, MappedBytes, Unused, Kept, Used, Left, Top;
    }

    [DllImport("libc")]
    private static extern Account mallinfo2();

    private static long Used()
    {
        for (int i = 0; i < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Account now = mallinfo2();
        return (long)(now.Used + now.MappedBytes);
    }

    public static TheoryData<string, int> All => new()
    {
        { "a cipher", 20_000 }, { "a block", 20_000 }, { "a hash", 20_000 }, { "a secret", 20_000 }, { "what was changed", 20_000 },
        { "a key of ML-KEM", 4_000 }, { "a key that is none", 4_000 }, { "a key that is too short", 4_000 }, { "a key of X25519", 4_000 },
        { "a signature", 2_000 }, { "a signature that has no room", 2_000 }, { "a signer", 1_000 },
    };

    [Theory]
    [MemberData(nameof(All))]
    public void Nothing_is_left_of(string what, int times)
    {
        const int Rounds = 8; // .NET takes some too, for the code that it makes better meanwhile: that is over after a few
        Assert.SkipUnless(NativeLibrary.TryLoad("libc.so.6", out nint libc) && NativeLibrary.TryGetExport(libc, "mallinfo2", out _), "Only glibc tells how much there is.");
        TlsCryptography awsLc = UnderTest.AwsLc;
        using var identity = new TestIdentity(TlsProfile.Web);
        using MLKem client = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        using TlsCipher cipher = awsLc.NewCipher(new byte[32]);
        byte[] key = new byte[32], nonce = new byte[TlsCipher.Nonce], tag = new byte[TlsCipher.Tag], text = new byte[100], into = new byte[TlsProfile.MostSignature], theirs = client.ExportEncapsulationKey(),
            none = [0xFF, 0xFF, .. theirs[2..]], point = [9, .. new byte[31]];
        Action does = what switch
        {
            "a cipher" => () => awsLc.NewCipher(key).Dispose(),
            "a block" => () => awsLc.NewBlock(key).Dispose(),
            "a hash" => () =>
            {
                using TlsHash hash = awsLc.NewHash(HashAlgorithmName.SHA384);
                hash.Add(text);
                hash.Current(into);
            },
            "a secret" => () =>
            {
                awsLc.Hmac(HashAlgorithmName.SHA384, key, text, into);
                awsLc.Extract(HashAlgorithmName.SHA384, key, text, into);
                awsLc.Expand(HashAlgorithmName.SHA384, key, text, into.AsSpan(0, 48));
            },
            "what was changed" => () => Assert.False(cipher.TryOpen(nonce, text, tag, into.AsSpan(0, 100), default)),
            "a key of ML-KEM" => () => Assert.True(awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, theirs, into, key)),
            "a key that is none" => () => Assert.False(awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, none, into, key)),
            "a key that is too short" => () => Assert.False(awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, theirs.AsSpan(1), into, key)),
            "a key of X25519" => () => Assert.True(awsLc.TryAgreeX25519(point, into.AsSpan(0, 32), key)),
            "a signature" => () => identity.Server.Identity.Sign(awsLc, text, into),
            "a signature that has no room" => () => Assert.Throws<CryptographicException>(() => identity.Server.Identity.Sign(awsLc, text, into.AsSpan(0, 10))),
            "a signer" => () =>
            {
                ServerIdentity another = new TlsCertificate(identity.CertificateFile, identity.KeyFile, TlsProfile.Web).Identity;
                another.Sign(awsLc, text, into);
                another.Dispose();
            },
            _ => throw new NotSupportedException(what),
        };

        double least = double.MaxValue;
        for (int round = 0; round < Rounds && least > 1; round++)
        {
            long before = Used();
            for (int i = 0; i < times; i++)
                does();
            least = Math.Min(least, (Used() - before) / (double)times);
        }

        Assert.True(least <= 1, $"Each leaves {least:F0} bytes.");
    }
}
