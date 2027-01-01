namespace Evariops.Http.Quic;

/// <summary>What many threads leave for one, which takes all of it at once. Nobody waits.</summary>
/// <param name="most">How many wait, about. Those behind them are lost.</param>
internal sealed class Mailbox<T>(int most)
{
    private sealed class Letter(T content)
    {
        public readonly T Content = content;
        public Letter? Next; // the one that came before
    }

    private Letter? _last;
    private int _count;

    public bool IsEmpty => Volatile.Read(ref _last) is null;

    /// <summary>Any thread.</summary>
    public void Put(T content)
    {
        if (Interlocked.Increment(ref _count) > most)
        {
            Interlocked.Decrement(ref _count);
            return;
        }

        var letter = new Letter(content);
        Letter? last = Volatile.Read(ref _last);
        while (true)
        {
            letter.Next = last;
            Letter? now = Interlocked.CompareExchange(ref _last, letter, last);
            if (now == last)
                return;
            last = now;
        }
    }

    /// <summary>All of it, in the order that it came in.</summary>
    public List<T> TakeAll()
    {
        var all = new List<T>();
        for (Letter? letter = Interlocked.Exchange(ref _last, null); letter is not null; letter = letter.Next)
            all.Add(letter.Content);
        Interlocked.Add(ref _count, -all.Count);
        all.Reverse();
        return all;
    }
}
