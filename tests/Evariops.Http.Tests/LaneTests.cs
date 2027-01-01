using Evariops.Http.Protocol;

namespace Evariops.Http.Tests;

/// <summary>One at a time is in the lane, all that is left there is done, in its order, and nobody waits.</summary>
public sealed class LaneTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(20);

    private static Lane.Turn Enter(Lane lane)
    {
        Assert.True(lane.TryEnter(out Lane.Turn turn));
        return turn;
    }

    /// <summary>Another thread does this, and is done with it once this returns.</summary>
    private static void Elsewhere(Action does)
    {
        var other = new Thread(() => does());
        other.Start();
        Assert.True(other.Join(s_guard));
    }

    /// <summary>A thread of its own, in the lane until it is told to go on.</summary>
    private static Task HoldAsync(Lane lane, ManualResetEventSlim entered, ManualResetEventSlim leaves) => Task.Factory.StartNew(() =>
    {
        using (Enter(lane))
        {
            entered.Set();
            Assert.True(leaves.Wait(s_guard));
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact]
    public void Who_is_there_may_enter_again_and_leaves_once()
    {
        int left = 0;
        var lane = new Lane(_ => left++);
        Assert.False(lane.IsHere);
        using (Enter(lane))
        {
            Assert.True(lane.IsHere);
            using (Enter(lane))
                lane.Do(static l => Assert.True(l.IsHere), lane);
            Assert.True(lane.IsHere);
            Assert.Equal(0, left);
        }

        Assert.False(lane.IsHere);
        Assert.Equal(1, left);
        lane.Do(static l => Assert.True(l.IsHere), lane);
        Assert.Equal(2, left);
    }

    [Fact]
    public async Task What_is_left_is_done_by_who_is_there_in_its_order()
    {
        using ManualResetEventSlim entered = new(), leaves = new();
        var done = new List<int>();
        int thread = 0, left = 0;
        var lane = new Lane(_ => left = done.Count);
        Task holds = HoldAsync(lane, entered, leaves);
        Assert.True(entered.Wait(s_guard, TestContext.Current.CancellationToken));
        Assert.False(lane.TryEnter(out _));
        for (int i = 0; i < 100; i++)
        {
            int number = i;
            lane.Do(d =>
            {
                Assert.True(lane.IsHere);
                thread = Environment.CurrentManagedThreadId;
                d.Add(number);
                if (number < 10)
                    lane.Do(d => d.Add(1000 + number), d); // it is his turn still
            }, done);
        }

        Assert.Empty(done);
        int here = Environment.CurrentManagedThreadId; // this may go on by the other one, once that is over
        leaves.Set();
        await holds;
        Assert.Equal(Enumerable.Range(0, 100).SelectMany(static i => i < 10 ? (int[])[i, 1000 + i] : [i]), done);
        Assert.NotEqual(here, thread);
        Assert.Equal(110, left);
        using (Enter(lane))
            Assert.Equal(110, done.Count);
    }

    /// <summary>
    /// A thread that is in the lane goes on with the code of others there, which may have seen that somebody has left something, as the end of a handler shows: what that code does next, by any of the ways in, is behind it.
    /// Who has his turn has it until it is over, and for all that he calls.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Who_goes_on_there_overtakes_nobody(bool isHandler)
    {
        var lane = new Lane();
        var done = new List<string>();
        Task waits = Task.CompletedTask;
        using (Enter(lane))
        {
            if (isHandler)
            {
                Assert.False(lane.LetHandlersIn(true));
                GoOn();
                Assert.True(lane.LetHandlersIn(false));
            }
            else
            {
                Elsewhere(() => _ = GoOnAsync());
                lane.DoLeft();
            }

            lane.DoLeft();
            Assert.Equal(["its turn", "left", "done", "awaited"], done);
            lane.Do(static d => d.Add("at once"), done);
        }

        await waits;
        Assert.Equal("at once", done[^1]);

        async Task GoOnAsync()
        {
            using (await lane.EnterAsync(Claim.OfConnection))
            {
                // It is over here, and the same thread goes on
            }

            GoOn();
        }

        void GoOn()
        {
            Assert.True(lane.IsHere);
            Assert.True(lane.TryEnter(out Lane.Turn turn)); // nothing is before
            using (turn)
            {
                Elsewhere(() => lane.Do(static d => d.Add("left"), done));
                Assert.True(lane.TryEnter(out Lane.Turn same));
                same.Dispose();
                lane.Do(static d => d.Add("its turn"), done);
            }

            Assert.False(lane.TryEnter(out _));
            lane.Do(static d => d.Add("done"), done);
            waits = AwaitAsync();
            Assert.Equal(["its turn"], done);
        }

        async Task AwaitAsync()
        {
            using (await lane.EnterAsync(Claim.OfConnection))
                done.Add("awaited");
        }
    }

    private sealed class Served : IServesAgain
    {
        public Turns Turns { get; } = new();

        public List<string> Done { get; } = [];
    }

    /// <summary>What is left for a request is done for that one: not once the object serves another, whoever left it and however.</summary>
    [Fact]
    public async Task What_comes_too_late_is_not_done_for_the_next()
    {
        var lane = new Lane();
        var served = new Served();
        Task before = null!;
        using (Enter(lane))
        {
            lane.Do(static s => s.Done.Add("its own"), served);
            Elsewhere(() =>
            {
                lane.Do(static s => s.Done.Add("late"), served);
                before = EnterAsync(new Claim(served.Turns));
            });
            served.Turns.Next(); // it is over, and the next begins
        }

        await Assert.ThrowsAsync<ClientGoneException>(() => before);
        var claim = new Claim(served.Turns);
        Assert.True(claim.Holds);
        served.Turns.Next();
        Assert.False(claim.Holds);
        await Assert.ThrowsAsync<ClientGoneException>(() => EnterAsync(claim)); // the lane is free, and he comes too late all the same
        Assert.False(lane.IsHere); // and nobody is left there
        await EnterAsync(new Claim(served.Turns));
        Assert.Equal(["its own", "entered"], served.Done);

        async Task EnterAsync(Claim claim)
        {
            using (await lane.EnterAsync(claim))
                served.Done.Add("entered");
        }
    }

    /// <summary>A handler never goes on in the lane, however soon the thread that is to go on with it does so.</summary>
    [Fact]
    public async Task Who_goes_out_is_out()
    {
        var lane = new Lane();
        int inside = 0;
        var all = new Task[20_000];
        using (Enter(lane))
        {
            for (int i = 0; i < all.Length; i++)
                all[i] = GoOutAsync(Environment.CurrentManagedThreadId);
        }

        await Task.WhenAll(all);
        Assert.Equal(0, inside);

        async Task GoOutAsync(int here)
        {
            await lane.OutAsync();
            if (Environment.CurrentManagedThreadId == here && lane.IsHere)
                Interlocked.Increment(ref inside);
        }
    }

    /// <summary>What is left while the last look is taken is done all the same, by the same one.</summary>
    [Fact]
    public void Nothing_is_forgotten_as_somebody_leaves()
    {
        int looks = 0, done = 0;
        Lane lane = null!;
        lane = new Lane(again =>
        {
            Assert.Equal(looks > 0, again);
            if (++looks < 5)
                Task.Run(() => lane.Do(_ => done++, this), TestContext.Current.CancellationToken).Wait(s_guard);
        });
        using (Enter(lane))
            Assert.Equal(0, looks);
        Assert.Equal((5, 4), (looks, done));
    }

    [Fact]
    public async Task A_piece_that_fails_is_told_of_and_keeps_nobody()
    {
        using ManualResetEventSlim entered = new(), leaves = new();
        var failures = new List<Exception>();
        var lane = new Lane(failed: failures.Add);
        Task holds = HoldAsync(lane, entered, leaves);
        Assert.True(entered.Wait(s_guard, TestContext.Current.CancellationToken));
        int done = 0;
        lane.Do(static _ => throw new InvalidOperationException("on purpose"), lane);
        lane.Do(_ => done++, lane);
        leaves.Set();
        await holds;
        Assert.Equal("on purpose", Assert.Single(failures).Message);
        Assert.Equal(1, done);
        Assert.Throws<InvalidOperationException>(() => lane.Do(static _ => throw new InvalidOperationException("here"), lane)); // who is there himself is told himself
        using (Enter(lane))
            Assert.Single(failures);
    }

    [Fact]
    public async Task Who_awaits_it_goes_on_in_it_and_handlers_do_not()
    {
        using ManualResetEventSlim entered = new(), leaves = new();
        var lane = new Lane();
        using (await lane.EnterAsync(Claim.OfConnection))
            Assert.True(lane.IsHere);
        Assert.False(lane.IsHere);
        Assert.True(lane.OutAsync().IsCompleted);
        Task holds = HoldAsync(lane, entered, leaves);
        Assert.True(entered.Wait(s_guard, TestContext.Current.CancellationToken));
        int holder = 0;
        Task waits = WaitAsync();
        Assert.False(waits.IsCompleted);
        leaves.Set();
        await Task.WhenAll(holds, waits);

        async Task WaitAsync()
        {
            using (await lane.EnterAsync(Claim.OfConnection))
            {
                Assert.True(lane.IsHere);
                holder = Environment.CurrentManagedThreadId;
            }

            Assert.True(lane.KeepsHandlersOut); // the lane is not his to leave
            await lane.OutAsync();
            Assert.False(lane.IsHere);
            Assert.NotEqual(0, holder);
        }
    }

    [Fact]
    public void Handlers_may_be_let_in()
    {
        var lane = new Lane();
        using (Enter(lane))
        {
            Assert.True(lane.KeepsHandlersOut);
            Assert.False(lane.LetHandlersIn(true));
            Assert.False(lane.KeepsHandlersOut);
            Assert.True(lane.OutAsync().IsCompleted);
            Assert.True(lane.LetHandlersIn(false));
            Assert.True(lane.KeepsHandlersOut);
        }

        Assert.False(lane.KeepsHandlersOut);
    }

    /// <summary>Many threads, by all the ways in: nothing of theirs is atomic, and nothing of it is lost.</summary>
    [Fact]
    public async Task Many_at_once()
    {
        const int Flows = 24, Turns = 20_000;
        int inside = 0, two = 0, total = 0, looks = 0;
        long order = 0;
        var last = new int[Flows];
        var lane = new Lane(_ => looks++);

        void Count()
        {
            if (++inside != 1)
                two++;
            total++;
            inside--;
        }

        await Task.WhenAll(Enumerable.Range(0, Flows).Select(flow => Task.Run(async () =>
        {
            for (int i = 1; i <= Turns; i++)
            {
                switch ((flow + i) % 3)
                {
                    case 0:
                        using (await lane.EnterAsync(Claim.OfConnection))
                            Count();
                        break;
                    case 1:
                        int number = i;
                        lane.Do(l =>
                        {
                            Count();
                            if (l[flow] >= number)
                                order++; // those of one thread are done in the order that it left them in
                            l[flow] = number;
                        }, last);
                        break;
                    default:
                        if (lane.TryEnter(out Lane.Turn turn))
                        {
                            using (turn)
                                Count();
                        }
                        else
                        {
                            lane.Do(_ => Count(), last);
                        }

                        break;
                }

                if (lane.KeepsHandlersOut)
                    await lane.OutAsync();
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        using (Enter(lane))
            Assert.Equal((0, Flows * Turns, 0L), (two, total, order));
        Assert.InRange(looks, 1, Flows * Turns + 1);
    }
}
