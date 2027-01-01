using Evariops.Http.Buffers;
using Evariops.IO.Rings;

namespace Evariops.Http.Tests;

/// <summary>The arrays that serve again: nobody has one that another has, whichever thread gives it back, and a ring has its own.</summary>
public sealed class ArraysTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 16)]
    [InlineData(16, 16)]
    [InlineData(17, 32)]
    [InlineData(4096, 4096)]
    [InlineData(65_537, 131_072)]
    [InlineData(16 << 20, 16 << 20)]
    [InlineData((16 << 20) + 1, (16 << 20) + 1)] // made for who asks, and for nobody else
    public void An_array_is_as_long_as_that_takes(int asked, int length)
    {
        for (int i = 0; i < 3; i++)
        {
            byte[] array = Arrays.Shared.Rent(asked);
            Assert.Equal(length, array.Length);
            Arrays.Shared.Return(array);
        }
    }

    [Fact]
    public void What_is_none_of_them_is_not_kept()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Arrays.Shared.Rent(-1));
        var others = new HashSet<byte[]>(Enumerable.Range(1, 100).Select(static i => new byte[100 + i]), ReferenceEqualityComparer.Instance);
        foreach (byte[] other in others)
            Arrays.Shared.Return(other);
        Arrays.Shared.Return([]);
        Assert.All(Enumerable.Range(0, 200), _ => Assert.Equal(128, Arrays.Shared.Rent(100).Length));
    }

    /// <summary>Rented on one thread, written there, and given back on another: by rings and by threads that are none.</summary>
    [Fact]
    public async Task Nobody_has_one_that_another_has()
    {
        int shared = 0;
        await using var rings = new RingPool(new RingPoolOptions { Rings = 2 });
        await Task.WhenAll(Enumerable.Range(0, 32).Select(flow => flow % 2 == 0 ? RunAsync(flow) : rings.Run(async () => await RunAsync(flow))));
        Assert.Equal(0, shared);

        async Task RunAsync(int flow)
        {
            var random = new Random(flow);
            var mine = new Queue<byte[]>();
            for (int i = 0; i < 3000; i++)
            {
                byte[] array = Arrays.Shared.Rent(random.Next(1, i % 100 == 0 ? 300_000 : 20_000));
                array.AsSpan().Fill((byte)flow);
                mine.Enqueue(array);
                if (i % 16 == 0)
                    await Task.Delay(0).ConfigureAwait(false);
                if (i % 64 == 0)
                    await Task.Yield();
                while (mine.Count > random.Next(60))
                {
                    byte[] over = mine.Dequeue();
                    if (over.AsSpan().ContainsAnyExcept((byte)flow))
                        Interlocked.Increment(ref shared);
                    Arrays.Shared.Return(over);
                }
            }
        }
    }

    /// <summary>A ring that gives more than it takes passes them on, and one that takes more than it gives has those: none is made once there are enough.</summary>
    [Fact]
    public async Task What_one_ring_gives_serves_another()
    {
        const int Length = 1 << 15;
        int together = Math.Min(8, 4 * Environment.ProcessorCount); // no more than wait to be passed on: with few processors, those are few
        await using var rings = new RingPool(new RingPoolOptions { Rings = 1 });
        var made = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < 500; i++)
        {
            byte[][] arrays = new byte[together][];
            await rings.Run(() =>
            {
                for (int a = 0; a < together; a++)
                    arrays[a] = Arrays.Shared.Rent(Length);
                return default;
            });
            foreach (byte[] array in arrays)
            {
                made.Add(array);
                Arrays.Shared.Return(array); // by this thread, which takes none
            }
        }

        Assert.InRange(made.Count, together, 500); // of thousands that were rented: others take some of them meanwhile
    }

    /// <summary>What a ring had last is what it has next, and it costs no memory.</summary>
    [Fact]
    public async Task A_ring_has_its_own()
    {
        await using var rings = new RingPool(new RingPoolOptions { Rings = 1 });
        await rings.Run(() =>
        {
            byte[][] arrays = [.. Enumerable.Range(0, 20).Select(static _ => Arrays.Shared.Rent(2000))];
            Assert.Equal(20, arrays.Distinct(ReferenceEqualityComparer.Instance).Count());
            long before = 0;
            for (int i = 0; i < 1000; i++)
            {
                if (i == 10)
                    before = GC.GetAllocatedBytesForCurrentThread();
                foreach (byte[] array in arrays)
                    Arrays.Shared.Return(array);
                for (int a = arrays.Length - 1; a >= 0; a--)
                    Assert.True(ReferenceEquals(arrays[a], Arrays.Shared.Rent(2000)));
            }

            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024); // a collection meanwhile counts what the thread had room for: that is 8 KB at the most, and the arrays are 40 MB
            return default;
        });
    }
}
