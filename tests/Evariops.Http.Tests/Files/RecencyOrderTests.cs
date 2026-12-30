using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>The one that leaves is the one that was left alone the longest, though nobody tells the order when a file is read.</summary>
public sealed class RecencyOrderTests
{
    private static KeptFile FileOf(long now) => new([], 0, default, []) { UsedAt = now };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_oldest_leaves_first_whatever_was_read_added_and_removed(int seed)
    {
        var random = new Random(seed);
        var order = new RecencyOrder();
        var files = new List<KeptFile>();
        long now = 0;
        int sure = 0;
        for (int step = 0; step < 20_000; step++)
        {
            now++;
            int what = random.Next(100);
            if (files.Count < 2 || what < 30)
            {
                files.Add(FileOf(now));
                order.Add(files[^1]);
            }
            else if (what < 70)
            {
                files[random.Next(files.Count)].Use(now);
            }
            else if (what < 80)
            {
                int which = random.Next(files.Count);
                order.Remove(files[which]);
                files.RemoveAt(which);
            }
            else
            {
                bool isSure = files.Count(static f => f.UsedAt > f.SeenAt) < RecencyOrder.MostLooks;
                KeptFile first = order.First();
                if (isSure)
                {
                    Assert.Equal(files.Min(static f => f.UsedAt), first.UsedAt);
                    sure++;
                }

                order.Remove(first);
                Assert.True(files.Remove(first));
            }

            Assert.Equal(files.Count, order.Count);
        }

        Assert.InRange(sure, 1000, int.MaxValue);
    }

    [Fact]
    public void When_all_were_read_since_few_are_looked_at_and_one_leaves()
    {
        const int Count = 10_000;
        var order = new RecencyOrder();
        KeptFile[] files = [.. Enumerable.Range(0, Count).Select(static n => FileOf(n))];
        foreach (KeptFile file in files)
            order.Add(file);
        for (int i = 0; i < Count; i++)
            files[i].Use(2 * Count - i); // in the opposite order
        KeptFile first = order.First();
        Assert.Equal(RecencyOrder.MostLooks, files.Count(static f => f.SeenAt >= Count));
        Assert.Equal(files.Take(RecencyOrder.MostLooks).Min(static f => f.UsedAt), first.UsedAt); // of those that had been left alone the longest before, the oldest
    }

    [Fact]
    public void A_file_that_is_asked_for_all_the_time_stays()
    {
        var order = new RecencyOrder();
        KeptFile wanted = FileOf(0);
        order.Add(wanted);
        for (long now = 1; now <= 5_000; now++)
        {
            order.Add(FileOf(now));
            wanted.Use(now);
            if (order.Count <= 200)
                continue;
            KeptFile first = order.First();
            Assert.NotSame(wanted, first);
            order.Remove(first);
        }
    }
}
