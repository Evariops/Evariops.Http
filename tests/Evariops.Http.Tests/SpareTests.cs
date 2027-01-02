using System.Collections.Concurrent;
using Evariops.Http.Buffers;
using Evariops.IO.Rings;

namespace Evariops.Http.Tests;

/// <summary>What serves one after the other is never had by two at once, whatever threads they go by.</summary>
public sealed class SpareTests
{
    private sealed class Tool
    {
        public int Users;
    }

    [Fact]
    public void One_that_is_given_back_serves_again()
    {
        var spare = new Spare<Tool>(static () => new Tool(), most: 100);
        var made = new HashSet<Tool>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < 10_000; i++)
        {
            Tool one = spare.Take();
            made.Add(one);
            spare.Give(one);
        }

        Assert.InRange(made.Count, 1, Environment.ProcessorCount); // this thread may have gone from one processor to another
    }

    [Fact]
    public async Task Nobody_has_one_that_another_has()
    {
        var spare = new Spare<Tool>(static () => new Tool(), most: 4);
        int shared = 0;
        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 2000; i++)
            {
                Tool one = spare.Take();
                if (Interlocked.Increment(ref one.Users) != 1)
                    Interlocked.Increment(ref shared);
                if (i % 16 == 0)
                    await Task.Yield(); // it is given back on another thread than it was taken on
                Interlocked.Decrement(ref one.Users);
                spare.Give(one);
            }
        }, TestContext.Current.CancellationToken)));
        Assert.Equal(0, shared);
    }

    [Fact]
    public void No_more_wait_than_was_told()
    {
        int made = 0;
        var spare = new Spare<Tool>(() =>
        {
            made++;
            return new Tool();
        }, most: 2);
        foreach (int _ in Enumerable.Range(0, 1000))
            spare.Give(new Tool());
        var taken = new ConcurrentBag<Tool>(Enumerable.Range(0, 1000).Select(_ => spare.Take()));
        int most = 2 * Environment.ProcessorCount + Environment.ProcessorCount / 2 + 1; // of each processor, and what they pass on to one another
        Assert.InRange(made, 1000 - most, 1000);
        Assert.Equal(1000, taken.Distinct().Count());
    }

    /// <summary>What is given back by others than those who take it is passed on, as much of it as was told, whatever the processors.</summary>
    [Fact]
    public void As_many_are_passed_on_as_was_told()
    {
        const int Most = 8, Crates = 50;
        int made = 0;
        var spare = new Spare<Tool>(() =>
        {
            made++;
            return new Tool();
        }, Most, Crates);
        foreach (int _ in Enumerable.Range(0, 1000))
            spare.Give(new Tool());
        foreach (int _ in Enumerable.Range(0, 1000))
            spare.Take();
        int passed = Crates * Most / 2;
        Assert.InRange(1000 - made, passed, passed + Most * Environment.ProcessorCount);
    }

    /// <summary>A ring has its own, and what was made for it serves it again.</summary>
    [Fact]
    public async Task A_ring_makes_no_more_than_it_needs_at_once()
    {
        int made = 0;
        var spare = new Spare<Tool>(() =>
        {
            Interlocked.Increment(ref made);
            return new Tool();
        }, most: 4);
        await using var rings = new RingPool(new RingPoolOptions { Rings = 1 });
        await rings.Run(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                (Tool one, Tool other) = (spare.Take(), spare.Take());
                Assert.NotSame(one, other);
                spare.Give(one);
                spare.Give(other);
            }

            return default;
        });
        Assert.Equal(2, made);
    }
}
