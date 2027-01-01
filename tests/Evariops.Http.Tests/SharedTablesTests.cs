using System.Collections.Concurrent;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests;

/// <summary>What all threads have in common, and none waits for: each finds what was put there and not taken away, and nobody has a place that somebody else has.</summary>
public sealed class SharedTablesTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(60);

    private static async Task OnManyAsync(int threads, Action<int> does)
    {
        using var all = new Barrier(threads); // they begin together
        await Task.WhenAll(Enumerable.Range(0, threads).Select(i => Task.Factory.StartNew(() =>
        {
            all.SignalAndWait(s_guard);
            does(i);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(s_guard, TestContext.Current.CancellationToken);
    }

    // ---- By a number -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(10)]
    [InlineData(200_000)] // whose places have become sixteen, twice
    public void What_is_there_is_found_until_it_is_taken_away(int count)
    {
        var table = new KeyTable<string>();
        for (int i = 0; i < count; i++)
            Assert.Equal($"{i}", table.GetOrAdd((ulong)i << 32, $"{i}"));
        Assert.Equal(count, table.Count);
        Assert.Equal(count, table.All().Distinct().Count());
        for (int i = 0; i < count; i++)
        {
            string there = table.Find((ulong)i << 32)!;
            Assert.Equal($"{i}", there);
            Assert.Same(there, table.GetOrAdd((ulong)i << 32, "another"));
            Assert.False(table.Remove((ulong)i << 32, "another")); // which is not there
        }

        Assert.Null(table.Find(1));
        for (int i = 0; i < count; i += 2)
            Assert.True(table.Remove((ulong)i << 32, table.Find((ulong)i << 32)!));
        for (int i = 0; i < count; i++)
            Assert.Equal(i % 2 == 0 ? null : $"{i}", table.Find((ulong)i << 32));
        Assert.Equal(count / 2, table.Count);
        Assert.Equal(count / 2, table.All().Count());
    }

    /// <summary>However many want the same number at once, one has it, and all are told who, while places become sixteen.</summary>
    [Fact]
    public async Task One_alone_has_a_number()
    {
        const int Threads = 8, Keys = 20_000;
        var table = new KeyTable<object>();
        var got = new object[Threads][];
        await OnManyAsync(Threads, thread =>
        {
            object[] own = got[thread] = new object[Keys];
            for (int i = 0; i < Keys; i++)
                own[i] = table.GetOrAdd((ulong)i, new object());
        });
        Assert.Equal(Keys, table.Count);
        Assert.Equal(Keys, table.All().Count());
        for (int i = 0; i < Keys; i++)
            Assert.All(got, own => Assert.Same(table.Find((ulong)i), own[i]));
    }

    /// <summary>Each thread has numbers of its own, that come and go, and others that stay: nothing that others do at the same places makes one be there or not.</summary>
    [Fact]
    public async Task What_others_do_changes_nothing_of_it()
    {
        const int Threads = 8, Rounds = 30_000, Own = 64;
        var table = new KeyTable<object>();
        int wrong = 0;
        await OnManyAsync(Threads, thread =>
        {
            var random = new Random(thread);
            var mine = new object?[Own];
            for (int i = 0; i < Rounds; i++)
            {
                int of = random.Next(Own);
                ulong key = (ulong)(of * Threads + thread);
                bool isRight = ReferenceEquals(table.Find(key), mine[of]);
                if (mine[of] is { } there)
                {
                    isRight &= table.Remove(key, there) && !table.Remove(key, there);
                    mine[of] = null;
                }
                else
                {
                    mine[of] = new object();
                    isRight &= ReferenceEquals(table.GetOrAdd(key, mine[of]!), mine[of]);
                }

                if (!isRight)
                    Interlocked.Increment(ref wrong);
            }

            for (int of = 0; of < Own; of++)
            {
                if (!ReferenceEquals(table.Find((ulong)(of * Threads + thread)), mine[of]))
                    Interlocked.Increment(ref wrong);
                if (mine[of] is { } last)
                    table.Remove((ulong)(of * Threads + thread), last);
            }
        });
        Assert.Equal((0, 0, 0), (wrong, table.Count, table.All().Count()));
    }

    /// <summary>What was made for nothing is not left behind, and each has the one that is there.</summary>
    [Fact]
    public async Task Of_what_there_are_few_there_is_one_of_each()
    {
        const int Threads = 8, Kinds = 30;
        var few = new Few<int, Tool>();
        var made = new ConcurrentBag<Tool>();
        var got = new Tool[Threads][];
        await OnManyAsync(Threads, thread => got[thread] = [.. Enumerable.Range(0, Kinds).Select(kind => few.GetOrAdd(kind, static (_, all) =>
        {
            var tool = new Tool();
            all.Add(tool);
            return tool;
        }, made))]);
        Assert.Equal(Kinds, few.All.Length);
        for (int kind = 0; kind < Kinds; kind++)
            Assert.All(got, own => Assert.Same(few.Find(kind), own[kind]));
        Assert.Null(few.Find(Kinds));
        Assert.Equal(Kinds, made.Count(static t => t.Disposed == 0));
        Assert.DoesNotContain(made, static t => t.Disposed > 1);
    }

    /// <summary>Servers start and stop at once: the bound is that of those that run, and that of the process once there is none.</summary>
    [Fact]
    public async Task The_least_of_what_servers_were_told_counts()
    {
        long before = HeldBytes.Most;
        HeldBytes.Limit(before - 5);
        await OnManyAsync(6, thread =>
        {
            for (int i = 0; i < 5_000; i++)
            {
                HeldBytes.Limit(before - 10 - thread);
                long most = HeldBytes.Most;
                Assert.InRange(most, before - 15, before - 10 - thread);
                HeldBytes.Forget(before - 10 - thread);
            }
        });
        Assert.Equal(before - 5, HeldBytes.Most);
        HeldBytes.Forget(before - 5);
        Assert.Equal(HeldBytes.Default, HeldBytes.Most);
    }

    // ---- Who is there ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Each_has_a_place_of_its_own()
    {
        const int Threads = 8, Each = 100_000, Held = 30; // nearly as many as there are places at first
        var roster = new Roster<object>();
        var stays = new ConcurrentBag<object>();
        int wrong = 0;
        await OnManyAsync(Threads, thread =>
        {
            var mine = new List<(int Place, object One)>();
            for (int i = 0; i < Each; i++)
            {
                object one = new();
                mine.Add((roster.Add(one), one));
                if (mine.Count < Held)
                    continue;
                (int place, object gone) = mine[i % Held];
                mine.RemoveAt(i % Held);
                if (!roster.Remove(place, gone) || roster.Remove(place, gone)) // once, and not somebody else, who may have its place by now
                    Interlocked.Increment(ref wrong);
            }

            foreach ((_, object one) in mine)
                stays.Add(one);
        });
        object[] there = [.. roster.All()];
        Assert.Equal((0, Threads * (Held - 1)), (wrong, there.Length));
        Assert.Equal(there.Length, roster.Count);
        Assert.Equal(stays.Count, there.Length);
        Assert.Equal(stays.Count, there.Distinct().Count());
        Assert.Empty(stays.Except(there));
    }

    /// <summary>There are a few places for each of the most that there were, however they came, and however long they stay: those that are free are found though others are crowded.</summary>
    [Theory]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(20_000)]
    public void There_are_a_few_places_for_each(int count)
    {
        for (int times = 0; times < 20; times++)
        {
            var roster = new Roster<object>();
            (int Place, object One)[] all = [.. Enumerable.Range(0, count).Select(static _ => new object()).Select(one => (roster.Add(one), one))];
            Assert.Equal(count, roster.Count);
            Assert.InRange(roster.Places, count, Math.Max(256, 8 * count));
            int places = roster.Places;
            for (int i = 0; i < 4 * count; i++) // as many as there were, for long
            {
                ref (int Place, object One) one = ref all[i * 7 % count];
                Assert.True(roster.Remove(one.Place, one.One));
                one.Place = roster.Add(one.One);
            }

            Assert.InRange(roster.Places, places, 8 * Math.Max(count, 256));
        }
    }

    // ---- From many to one --------------------------------------------------------------------------------------

    /// <summary>What each gives comes in its order, and all of it, though he who takes waits for most of them; and once it is closed, what was given before is taken still, and nothing is after.</summary>
    [Fact]
    public async Task What_is_given_is_taken_in_its_order()
    {
        const int Threads = 6, Each = 30_000;
        var given = new Handover<Tuple<int, int>>();
        Task<int[]> taking = Task.Run(async () =>
        {
            int[] last = new int[Threads];
            while (await given.TakeAsync() is { } one)
                last[one.Item1] = one.Item2 == last[one.Item1] + 1 ? one.Item2 : int.MinValue;
            return last;
        }, TestContext.Current.CancellationToken);
        await OnManyAsync(Threads, thread =>
        {
            for (int i = 1; i <= Each; i++)
            {
                Assert.True(given.TryGive(new(thread, i)));
                if (i % 64 == 0)
                    Thread.Yield(); // so that he waits now and then
            }
        });
        given.Close();
        given.Close();
        Assert.False(given.TryGive(new(0, 0)));
        Assert.All(await taking.WaitAsync(s_guard, TestContext.Current.CancellationToken), static last => Assert.Equal(Each, last));
        Assert.Null(await given.TakeAsync());
        Assert.Null(given.TryTake());
    }

    [Fact]
    public async Task Who_waits_is_told_that_nothing_comes()
    {
        var given = new Handover<string>();
        ValueTask<string?> first = given.TakeAsync();
        Assert.False(first.IsCompleted);
        Assert.True(given.TryGive("one") && given.TryGive("two"));
        Assert.Equal("one", await first);
        Assert.Equal("two", given.TryTake());
        Assert.Null(given.TryTake());
        ValueTask<string?> waits = given.TakeAsync();
        given.Close();
        Assert.Null(await waits);

        // And what waits when it is closed is for who takes
        given = new Handover<string>();
        Assert.True(given.TryGive("one") && given.TryGive("two"));
        given.Close();
        Assert.Equal(("one", "two", null), (await given.TakeAsync(), await given.TakeAsync(), await given.TakeAsync()));
    }

    // ---- Those that serve one at a time ------------------------------------------------------------------------

    private sealed class Tool : IDisposable
    {
        public int Users, Disposed;

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public async Task One_that_waits_serves_one_at_a_time()
    {
        var made = new ConcurrentBag<Tool>();
        var idle = new Idle<Tool>();
        int shared = 0, threads = Environment.ProcessorCount + 4;
        await OnManyAsync(threads, _ =>
        {
            for (int i = 0; i < 5_000; i++)
            {
                if (idle.Take() is not { } tool)
                    made.Add(tool = new Tool());
                if (Interlocked.Increment(ref tool.Users) != 1 || tool.Disposed != 0)
                    Interlocked.Increment(ref shared);
                Interlocked.Decrement(ref tool.Users);
                idle.Give(tool);
            }
        });
        Assert.Equal(0, shared);
        Assert.InRange(made.Count, 1, 5_000);
        idle.Dispose();
        Assert.Null(idle.Take());
        Assert.All(made, static t => Assert.Equal(1, t.Disposed)); // each once, those for which there was no place too
    }
}
