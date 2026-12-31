using System.Collections.Concurrent;
using Evariops.Http.Buffers;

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
        Assert.InRange(made, 1000 - 2 * Environment.ProcessorCount, 1000);
        Assert.Equal(1000, taken.Distinct().Count());
    }
}
