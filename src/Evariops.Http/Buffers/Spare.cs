namespace Evariops.Http.Buffers;

/// <summary>
/// What takes long to make, or much memory, and serves one at a time. Whoever takes one has it alone, until it gives it back or lets it go: it is not of a thread, which goes from one request to another whenever one of
/// them waits, and nothing that two have at once can be had here. Those that wait are kept by ring, and by processor for the other threads (<see cref="Stock{T}"/>), so that two of them have nothing in common. Any thread.
/// </summary>
internal sealed class Spare<T> where T : class
{
    private readonly Func<T> _make;
    private readonly Stock<Crates<T>> _stock;

    /// <param name="make">Makes another, when there is none.</param>
    /// <param name="most">How many wait, at the most, for each ring and for each processor.</param>
    /// <param name="crates">
    /// How many times half of that wait beside, for those who take more than they give. 0: as few as there are processors, for what takes much memory. What each request has is given back by the thread that ends it, which is often
    /// not the one that began it: there are as many on their way as there are requests at once, and that is of the clients, and not of the processors.
    /// </param>
    public Spare(Func<T> make, int most, int crates = 0)
    {
        var shelf = new Shelf<Crates<T>.Place[]>(crates > 0 ? crates : Math.Min(Environment.ProcessorCount, 16) / 2 + 1);
        (_make, _stock) = (make, new Stock<Crates<T>>(() => new Crates<T>(Math.Max(1, most / 2), shelf), shelf.Clear));
    }

    /// <summary>One that nobody else has.</summary>
    public T Take()
    {
        if (_stock.OfRing is { } own)
            return own.Take() ?? _make();
        Crates<T> kept = _stock.Take();
        T? one = kept.Take();
        _stock.PutBack(kept);
        return one ?? _make();
    }

    /// <summary>It is used no more: another may have it from now on. One that has failed is not given back.</summary>
    public void Give(T item)
    {
        if (_stock.OfRing is { } own)
        {
            own.Give(item);
            return;
        }

        Crates<T> kept = _stock.Take();
        kept.Give(item);
        _stock.PutBack(kept);
    }
}
