using System.Net;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests;

public sealed class ClientCountsTests
{
    [Theory]
    [InlineData("192.0.2.1", "192.0.2.1", true)]
    [InlineData("192.0.2.1", "192.0.2.2", false)]
    [InlineData("192.0.2.1", "::ffff:192.0.2.1", true)]                 // the same, heard by an address of IPv6
    [InlineData("::ffff:192.0.2.1", "::ffff:192.0.2.2", false)]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:1:2:3", true)]    // one network, one client
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("fe80::1", "fe80::2", false)]                           // neighbours
    [InlineData("::1", "127.0.0.1", false)]
    public void An_address_is_that_of_one_client(string one, string other, bool isSame) =>
        Assert.Equal(isSame, ClientCounts.KeyOf(IPAddress.Parse(one)) == ClientCounts.KeyOf(IPAddress.Parse(other)));

    [Fact]
    public void Each_has_its_own_count()
    {
        var counts = new ClientCounts(2);
        Assert.True(counts.TryAdd(1) && counts.TryAdd(1) && counts.TryAdd(2));
        Assert.False(counts.TryAdd(1));
        counts.Remove(1);
        Assert.True(counts.TryAdd(1));
        Assert.Equal(2, counts.Count);
        counts.Remove(1);
        counts.Remove(1);
        counts.Remove(2);
        Assert.Equal(0, counts.Count); // who has left is forgotten
    }

    /// <summary>Connections come and go on several threads: nobody has too many at any time, and nothing is left at the end.</summary>
    [Fact]
    public void Counts_are_right_when_many_come_and_go()
    {
        const int Most = 5;
        var counts = new ClientCounts(Most);
        int[] held = new int[3];
        Parallel.For(0, 8, new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken }, worker =>
        {
            var random = new Random(worker);
            for (int i = 0; i < 20_000; i++)
            {
                int key = random.Next(held.Length);
                if (!counts.TryAdd((ulong)key))
                    continue;
                Assert.InRange(Interlocked.Increment(ref held[key]), 1, Most);
                Interlocked.Decrement(ref held[key]);
                counts.Remove((ulong)key);
            }
        });
        Assert.Equal(0, counts.Count);
    }
}
