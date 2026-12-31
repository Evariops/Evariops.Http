using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using Evariops.Http.AwsLc;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>What a server does all day: many connections at once, each with secrets of its own, that leave nothing behind and cost nothing that has to be collected.</summary>
public sealed class ConnectionTests
{
    private readonly TlsCryptography _awsLc = UnderTest.AwsLc;

    /// <summary>What the two ends agree on is of one connection and of no other, whatever the client sends.</summary>
    [Fact]
    public void No_two_connections_have_the_same_secret()
    {
        const int Count = 2000;
        using MLKem small = MLKem.GenerateKey(MLKemAlgorithm.MLKem768), large = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);
        byte[] point = Convert.FromHexString("DE9EDB7D7B7DC1B4D35B61C2ECE435373F8343C85B78674DADFC7E146F882B4F"); // Bob's (RFC 7748, 6.1)
        foreach ((string what, int told, Func<byte[], byte[], bool> agrees) in ((string, int, Func<byte[], byte[], bool>)[])
            [("ML-KEM-768", 1088, (o, s) => _awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, small.ExportEncapsulationKey(), o, s)),
            ("ML-KEM-1024", 1568, (o, s) => _awsLc.TryEncapsulate(MLKemAlgorithm.MLKem1024, large.ExportEncapsulationKey(), o, s)),
            ("X25519", 32, (o, s) => _awsLc.TryAgreeX25519(point, o, s))])
        {
            var all = new ConcurrentDictionary<string, int>();
            Parallel.For(0, Count, i =>
            {
                byte[] ours = new byte[told], secret = new byte[32];
                Assert.True(agrees(ours, secret));
                all.TryAdd(Convert.ToHexString(ours), i);
                all.TryAdd(Convert.ToHexString(secret), i);
            });
            Assert.True(all.Count == 2 * Count, $"{what}: {(2 * Count) - all.Count} came twice.");
        }
    }

    /// <summary>All at once, some with what was changed on its way: none hears of the errors of another, nor has a byte of it.</summary>
    [Fact]
    public void Many_go_on_at_once()
    {
        Parallel.For(0, 64, connection =>
        {
            var random = new Random(connection);
            byte[] key = new byte[32], nonce = new byte[TlsCipher.Nonce], text = new byte[2000], sealedText = new byte[2000], opened = new byte[2000], tag = new byte[TlsCipher.Tag], hash = new byte[48], again = new byte[48];
            random.NextBytes(key);
            using TlsCipher ours = _awsLc.NewCipher(key), theirs = _awsLc.NewCipher(key);
            using TlsHash said = _awsLc.NewHash(HashAlgorithmName.SHA384);
            using var known = IncrementalHash.CreateHash(HashAlgorithmName.SHA384);
            for (int record = 0; record < 500; record++)
            {
                BitConverter.TryWriteBytes(nonce, record);
                int length = random.Next(text.Length);
                random.NextBytes(text.AsSpan(0, length));
                ours.Seal(nonce, text.AsSpan(0, length), sealedText.AsSpan(0, length), tag, key);
                if (record % 3 == 0)
                {
                    tag[random.Next(tag.Length)] ^= 1;
                    Assert.False(theirs.TryOpen(nonce, sealedText.AsSpan(0, length), tag, opened.AsSpan(0, length), key));
                    Assert.Equal(0u, Native.ERR_get_error());
                }
                else
                {
                    Assert.True(theirs.TryOpen(nonce, sealedText.AsSpan(0, length), tag, opened.AsSpan(0, length), key));
                    Assert.True(text.AsSpan(0, length).SequenceEqual(opened.AsSpan(0, length)));
                }

                said.Add(text.AsSpan(0, length));
                known.AppendData(text.AsSpan(0, length));
            }

            said.Current(hash);
            known.GetCurrentHash(again);
            Assert.Equal(again, hash);
        });
    }

    /// <summary>A block is ended by one thread while another is at it, though nobody should: the process goes on.</summary>
    [Fact]
    public async Task A_block_that_is_ended_while_it_is_used()
    {
        for (int round = 0; round < 2000; round++)
        {
            TlsBlock block = _awsLc.NewBlock(new byte[32]);
            var begun = new ManualResetEventSlim();
            Task other = Task.Run(() =>
            {
                byte[] into = new byte[TlsBlock.Length];
                try
                {
                    while (true)
                    {
                        block.Encrypt(into, into);
                        begun.Set();
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            }, TestContext.Current.CancellationToken);
            begun.Wait(TestContext.Current.CancellationToken);
            block.Dispose();
            await other;
        }
    }

    /// <summary>The keys of a block are in memory that .NET will give to somebody else.</summary>
    [Fact]
    public void Nothing_is_left_of_the_keys_of_a_block()
    {
        TlsBlock block = _awsLc.NewBlock(RandomNumberGenerator.GetBytes(32));
        var keys = (byte[])typeof(AesBlock).GetField("_schedule", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(block)!;
        Assert.InRange(keys.Count(static b => b != 0), 200, keys.Length);
        block.Dispose();
        Assert.False(keys.AsSpan(0, 240).ContainsAnyExcept((byte)0)); // behind them is how many there are
    }

    /// <summary>What each record and each packet does makes nothing that .NET has to collect; what each connection does makes what holds its keys, and little else.</summary>
    [Fact]
    public void What_is_done_for_each_record_allocates_nothing()
    {
        byte[] key = new byte[32], nonce = new byte[TlsCipher.Nonce], tag = new byte[TlsCipher.Tag], text = new byte[1200], into = new byte[TlsSignature.Most], point = [9, .. new byte[31]];
        using MLKem client = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        byte[] theirs = client.ExportEncapsulationKey();
        using var identity = new TestIdentity(TlsSignature.EcdsaP384);
        using TlsCipher cipher = _awsLc.NewCipher(key);
        using TlsBlock block = _awsLc.NewBlock(key);
        using TlsHash hash = _awsLc.NewHash(HashAlgorithmName.SHA384);
        AssertAllocates("Seal", 0, () => cipher.Seal(nonce, text, text, tag, key));
        AssertAllocates("TryOpen", 0, () => cipher.TryOpen(nonce, text, tag, into.AsSpan(0, 1200), key));
        AssertAllocates("Encrypt", 0, () => block.Encrypt(s_block, into));
        AssertAllocates("Hash", 0, () =>
        {
            hash.Add(text);
            hash.Current(into);
            hash.Restart();
        });
        AssertAllocates("Hmac", 0, () => _awsLc.Hmac(HashAlgorithmName.SHA384, key, text, into));
        AssertAllocates("Extract", 0, () => _awsLc.Extract(HashAlgorithmName.SHA384, key, text, into));
        AssertAllocates("Expand", 0, () => _awsLc.Expand(HashAlgorithmName.SHA384, key, text, into.AsSpan(0, 48)));
        AssertAllocates("X25519", 0, () => _awsLc.TryAgreeX25519(point, into.AsSpan(0, 32), key));
        AssertAllocates("ML-KEM", 100, () => _awsLc.TryEncapsulate(MLKemAlgorithm.MLKem768, theirs, into, key));
        AssertAllocates("Sign", 100, () => identity.Server.Identity.Sign(_awsLc, text, into));
    }

    private static readonly byte[] s_block = new byte[TlsBlock.Length];

    private static void AssertAllocates(string what, long most, Action does)
    {
        const int Times = 200;
        long least = long.MaxValue;
        for (int round = 0; round < 5 && least > most; round++) // the first times, .NET may still be at its own code
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Times; i++)
                does();
            least = Math.Min(least, (GC.GetAllocatedBytesForCurrentThread() - before) / Times);
        }

        Assert.True(least <= most, $"{what} allocates {least} bytes.");
    }
}
