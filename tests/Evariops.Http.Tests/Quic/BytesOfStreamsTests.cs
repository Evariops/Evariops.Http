using System.Buffers;
using Evariops.Http.Buffers;
using Evariops.Http.Quic;

namespace Evariops.Http.Tests.Quic;

/// <summary>The parts that a stream is made of, each against something that does the same slowly: what comes and what leaves, in any order, twice or lost.</summary>
public sealed class BytesOfStreamsTests
{
    /// <summary>What was there is not to be had any more, by who forgets to ask how many there are.</summary>
    [Fact]
    public void Ranges_that_are_gone_are_not_given()
    {
        var ranges = new Ranges();
        Assert.Throws<ArgumentOutOfRangeException>(() => ranges[0]);
        ranges.Add(3, 5);
        Assert.Equal((3, 5), ranges[0]);
        ranges.Clear();
        Assert.Throws<ArgumentOutOfRangeException>(() => ranges[0]);
    }

    /// <summary>A packet may say that a stream ends, and nothing else: that it has come says nothing of the bytes, whatever came of those of the stream before.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_end_without_bytes_acknowledges_none(bool servedBefore)
    {
        var bytes = new Outgoing();
        if (servedBefore)
        {
            bytes.Write(new byte[10]);
            bytes.Next(100, 100);
            bytes.Acknowledge(0, 10);
            Assert.Equal(10, bytes.Acknowledged);
            bytes.Begin();
        }

        bytes.Write([1, 2, 3]);
        Assert.Equal((0, 3), bytes.Next(100, 100));
        bytes.Acknowledge(3, 3);
        Assert.Equal(0, bytes.Acknowledged);
        bytes.Lose(0, 3);
        Assert.Equal((0, 3), bytes.Next(100, 100));
        var packet = new byte[3];
        var writer = new FrameWriter(packet);
        bytes.WriteTo(ref writer, 0, 3);
        Assert.Equal([1, 2, 3], packet);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Ranges_are_what_a_set_of_numbers_is(int seed)
    {
        var random = new Random(seed);
        var ranges = new Ranges();
        var all = new SortedSet<long>();
        for (int i = 0; i < 5000; i++)
        {
            long start = random.Next(300), end = start + random.Next(8);
            switch (random.Next(14))
            {
                case 0:
                    start = Math.Min(start, 100);
                    ranges.RemoveBelow(start);
                    all.RemoveWhere(n => n < start);
                    break;
                case 1 when ranges.Count > 0:
                    long count = 1 + random.Next((int)(ranges[0].End - ranges[0].Start));
                    ranges.RemoveFirst(count);
                    for (; count > 0; count--)
                        all.Remove(all.Min);
                    break;
                case 3 or 4:
                    ranges.Remove(start, end + 5);
                    all.RemoveWhere(n => n >= start && n < end + 5);
                    break;
                case 2 when random.Next(20) == 0:
                    ranges.Clear();
                    all.Clear();
                    break;
                default:
                    ranges.Add(start, end);
                    for (long n = start; n < end; n++)
                        all.Add(n);
                    break;
            }

            var expected = new List<(long, long)>();
            foreach (long n in all)
            {
                if (expected.Count > 0 && expected[^1].Item2 == n)
                    expected[^1] = (expected[^1].Item1, n + 1);
                else
                    expected.Add((n, n + 1));
            }

            Assert.Equal(expected, Enumerable.Range(0, ranges.Count).Select(at => ranges[at]));
            Assert.Equal(all.Contains(start) && all.Contains(start + 1), ranges.Has(start, start + 2));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void What_comes_is_read_in_its_order(int seed)
    {
        var random = new Random(seed);
        var text = new byte[200_000];
        random.NextBytes(text);
        var there = new bool[text.Length + 1];
        var incoming = new Incoming();
        int read = 0, ready = 0;
        while (read < text.Length)
        {
            int start = Math.Clamp(ready + random.Next(-2000, 6000), 0, text.Length), length = Math.Min(random.Next(3000), text.Length - start);
            incoming.Write(start, text.AsSpan(start, length));
            there.AsSpan(start, length).Fill(true);
            while (there[ready])
                ready++;
            Assert.Equal((read, ready), (incoming.Read, incoming.Ready));
            Assert.True(incoming.Bytes.SequenceEqual(text.AsSpan(read, ready - read)));
            int taken = random.Next(3) == 0 ? ready - read : random.Next(ready - read + 1);
            incoming.Consume(taken);
            read += taken;
        }

        Assert.True(incoming.Bytes.IsEmpty);
    }

    /// <summary>A client that leaves a hole before every byte makes the server look through all of them, for each: there is an end to it.</summary>
    [Fact]
    public void There_are_not_holes_without_end()
    {
        var incoming = new Incoming();
        QuicException error = Assert.Throws<QuicException>(() =>
        {
            for (int i = 1; i < 10_000; i++)
                incoming.Write(2 * i, [1]);
        });
        Assert.Equal(QuicError.Internal, error.Error);
    }

    /// <summary>What was taken is the reader's: what comes next, and what had come behind a hole, is written elsewhere.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void What_was_taken_does_not_change(int seed)
    {
        var random = new Random(seed);
        var text = new byte[200_000];
        random.NextBytes(text);
        var incoming = new Incoming();
        List<(int At, int Length)> pieces = [];
        for (int at = 0, length; at < text.Length; at += length)
            pieces.Add((at, length = Math.Min(1 + random.Next(1200), text.Length - at)));
        for (int i = 0; i < pieces.Count; i++) // each comes a little out of its place
        {
            int other = Math.Min(pieces.Count - 1, i + random.Next(random.Next(10) == 0 ? 40 : 3));
            (pieces[i], pieces[other]) = (pieces[other], pieces[i]);
        }

        var taken = new List<(int At, ReadOnlyMemory<byte> Bytes, byte[] Array)>();
        int read = 0;
        foreach ((int at, int length) in pieces)
        {
            incoming.Write(at, text.AsSpan(at, length));
            if (random.Next(4) != 0)
                continue;
            ReadOnlyMemory<byte> piece = incoming.Take(out byte[]? array);
            Assert.Equal(piece.IsEmpty, array is null);
            if (array is null)
                continue;
            taken.Add((read, piece, array));
            read += piece.Length;
            Assert.Equal(read, incoming.Read);
            foreach ((int from, ReadOnlyMemory<byte> bytes, _) in taken)
                Assert.True(bytes.Span.SequenceEqual(text.AsSpan(from, bytes.Length)));
            if (taken.Count > 3)
            {
                taken[0].Array.AsSpan().Fill(0xEE); // whoever has it does with it what they like
                Arrays.Shared.Return(taken[0].Array);
                taken.RemoveAt(0);
            }
        }

        Assert.True(incoming.Take(out _).Span.SequenceEqual(text.AsSpan(read)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void What_leaves_stays_until_it_has_come(int seed)
    {
        var random = new Random(seed);
        var text = new byte[300_000];
        random.NextBytes(text);
        var pool = new WatchedPool();
        var outgoing = new Outgoing(pool);
        var had = new bool[text.Length];
        var flying = new List<(long Offset, int Length)>();
        var given = new List<(long End, byte[] Array)>();
        int written = 0, cost = 0;
        long most = 0;
        while (outgoing.Acknowledged < text.Length)
        {
            if (written < text.Length && random.Next(3) == 0)
            {
                int length = Math.Min(random.Next(8000), text.Length - written);
                int how = length == 0 ? 0 : random.Next(3);
                if (how == 0)
                {
                    outgoing.Write(text.AsSpan(written, length));
                }
                else if (how == 1)
                {
                    outgoing.Add(text.AsMemory(written, length), null, 0);
                }
                else
                {
                    byte[] array = pool.Rent(length + 7);
                    text.AsSpan(written, length).CopyTo(array.AsSpan(7));
                    outgoing.Add(array.AsMemory(7, length), array, array.Length);
                    given.Add((written + length, array));
                }

                cost = Math.Max(cost, outgoing.Cost);
                written += length;
                Assert.Equal(written, outgoing.Written);
            }

            most += random.Next(4000);
            if (outgoing.HasToSend(most))
            {
                (long offset, int length) = outgoing.Next(1 + random.Next(1200), most);
                Assert.InRange(length, 1, 1200);
                Assert.True(offset + length <= most && offset + length <= outgoing.Sent);
                var piece = new byte[length];
                var writer = new FrameWriter(piece);
                outgoing.WriteTo(ref writer, offset, length);
                Assert.Equal(0, writer.Left);
                Assert.True(piece.AsSpan().SequenceEqual(text.AsSpan((int)offset, length)));
                flying.Add((offset, length));
            }

            if (flying.Count == 0 || random.Next(2) == 0)
                continue;
            int which = random.Next(flying.Count);
            (long start, int count) = flying[which];
            bool isRepeated = random.Next(6) == 0; // while the first may still come
            if (!isRepeated)
                flying.RemoveAt(which);
            if (isRepeated || random.Next(3) == 0)
            {
                outgoing.Lose(start, start + count);
            }
            else
            {
                outgoing.Acknowledge(start, start + count);
                had.AsSpan((int)start, count).Fill(true);
            }

            int all = Array.IndexOf(had, false) is >= 0 and int hole ? hole : had.Length;
            Assert.Equal(all, outgoing.Acknowledged);
            Assert.All(given, g => Assert.Equal(g.End <= all, !pool.IsRented(g.Array)));
        }

        Assert.True(cost > 0);
        Assert.Equal((0, 0), (outgoing.Cost, pool.Rented));
    }

    /// <summary>A pool that knows which of its arrays are not back, and takes none that is not one of these.</summary>
    private sealed class WatchedPool : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> _rented = [];

        public int Rented => _rented.Count;

        public bool IsRented(byte[] array) => _rented.Contains(array);

        public override byte[] Rent(int minimumLength)
        {
            var array = new byte[Outgoing.CostOf(minimumLength)];
            _rented.Add(array);
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.True(_rented.Remove(array));
            array.AsSpan().Fill(0xEE);
        }
    }

    /// <summary>What the client has already does not leave again, though a packet that held it is lost.</summary>
    [Fact]
    public void What_came_otherwise_is_not_sent_again()
    {
        var outgoing = new Outgoing();
        outgoing.Write(new byte[100]);
        outgoing.Next(100, 100);
        outgoing.Acknowledge(10, 20);
        outgoing.Acknowledge(40, 50);
        outgoing.Lose(5, 60);
        var again = new List<(long, int)>();
        while (outgoing.HasToSend(100))
            again.Add(outgoing.Next(1000, 100));
        Assert.Equal([(5, 5), (20, 20), (50, 10)], again);
    }

    /// <summary>What was taken for lost, and was only late, is there: nobody has its bytes any more.</summary>
    [Fact]
    public void What_was_only_late_is_not_sent_again()
    {
        var outgoing = new Outgoing();
        outgoing.Write(new byte[100]);
        outgoing.Next(60, 100);
        outgoing.Next(40, 100);
        outgoing.Lose(0, 100);
        outgoing.Acknowledge(0, 60);
        Assert.Equal((60, 40), outgoing.Next(1000, 100));
        outgoing.Lose(60, 100);
        outgoing.Acknowledge(60, 100);
        Assert.False(outgoing.HasToSend(100));
        Assert.Equal(0, outgoing.Cost);
    }

    /// <summary>A packet that has told how many bytes follow does not leave without them: in their place is what the memory held before.</summary>
    [Theory]
    [InlineData(0, 101)]
    [InlineData(100, 1)]
    [InlineData(0, 10)]
    public void What_is_not_held_makes_no_packet(long offset, int length)
    {
        var outgoing = new Outgoing();
        outgoing.Write(new byte[50]);
        outgoing.Write(new byte[50]);
        if (length == 10)
        {
            outgoing.Next(50, 100);
            outgoing.Acknowledge(0, 50); // the first are not held any more
        }

        Assert.Throws<InvalidOperationException>(() =>
        {
            var writer = new FrameWriter(new byte[200]);
            outgoing.WriteTo(ref writer, offset, length);
        });
    }

    /// <summary>What is given up is given back, and nothing more leaves.</summary>
    [Fact]
    public void What_is_given_up_is_given_back()
    {
        var pool = new WatchedPool();
        var outgoing = new Outgoing(pool);
        outgoing.Write(new byte[10]);
        byte[] array = pool.Rent(10);
        outgoing.Add(array.AsMemory(0, 10), array, array.Length);
        outgoing.Next(15, 100);
        outgoing.Lose(0, 5);
        outgoing.Release();
        Assert.Equal((0, 0, false), (pool.Rented, outgoing.Cost, outgoing.HasToSend(100)));
        Assert.Equal(15, outgoing.Written);
    }

    [Fact]
    public void Packets_that_were_sent_are_found_by_their_number()
    {
        var random = new Random(1);
        var sent = new SentPackets();
        var there = new SortedDictionary<long, long[]>();
        long told = 0;
        for (int i = 0; i < 5000; i++)
        {
            if (random.Next(10) < (i < 2500 ? 7 : 4)) // more and more of them, and then less
            {
                var tells = new long[random.Next(5)];
                foreach (ref long one in tells.AsSpan())
                    sent.Add(new Sent(Told.Room, Start: one = told++));
                there.Add(sent.Next, tells);
                sent.Close(time: i, size: 100, isEliciting: true);
                continue;
            }

            long number = random.Next((int)Math.Max(0, sent.First - 3), (int)sent.Next + 3);
            bool isThere = there.Remove(number, out long[]? expected);
            Assert.Equal(isThere, sent.TryGet(number, out SentPacket packet));
            if (isThere)
            {
                sent.Remove(number);
                Assert.False(sent.TryGet(number, out _));
                Assert.Equal(expected!, Enumerable.Range(0, packet.Count).Select(at => sent[packet.First + at].Start));
            }

            Assert.Equal(100 * there.Count, sent.Flying);
            sent.Trim();
            Assert.Equal(there.Count > 0 ? there.Keys.First() : sent.Next, sent.First);
        }
    }
}
