using Evariops.IO.Rings;

namespace Evariops.Http.Buffers;

/// <summary>
/// What each ring has of its own, which its thread alone uses, and nothing of which is atomic. The other threads have that of the processor that they run on: one of them takes it for as long as it uses it, and who finds it gone
/// takes another. Nobody ever waits for it.
/// </summary>
internal sealed class Stock<T> where T : class
{
    private const int Apart = 128 / 8; // references between the places of two processors, which share no line then, nor two that are fetched together

    private readonly Func<T> _make;
    private readonly RingLocal<T> _ofRings;
    private readonly T?[] _ofProcessors = new T?[Environment.ProcessorCount * Apart];

    /// <param name="make">Makes one, for a ring or for a processor.</param>
    /// <param name="emptyShelves">Gives up what those have in common, as all that the processors have is given up now and then (<see cref="Unused"/>).</param>
    public Stock(Func<T> make, Action emptyShelves)
    {
        (_make, _ofRings) = (make, new RingLocal<T>(make));
        Unused.Tell(() =>
        {
            for (int i = 0; i < _ofProcessors.Length; i += Apart)
            {
                if (Volatile.Read(ref _ofProcessors[i]) is not null)
                    Interlocked.Exchange(ref _ofProcessors[i], null);
            }

            emptyShelves();
        });
    }

    /// <summary>That of the ring, for its thread. Null on any other: <see cref="Take"/>.</summary>
    public T? OfRing => _ofRings.Current;

    /// <summary>For a thread that is no ring's: the caller alone has it, until <see cref="PutBack"/>.</summary>
    public T Take()
    {
        T?[] all = _ofProcessors;
        int place = Thread.GetCurrentProcessorId() * Apart % all.Length;
        for (int looked = 0; looked < all.Length; looked += Apart)
        {
            if (Volatile.Read(ref all[place]) is not null && Interlocked.Exchange(ref all[place], null) is { } one)
                return one;
            place = place + Apart == all.Length ? 0 : place + Apart;
        }

        return _make();
    }

    public void PutBack(T one)
    {
        T?[] all = _ofProcessors;
        int place = Thread.GetCurrentProcessorId() * Apart % all.Length;
        for (int looked = 0; looked < all.Length; looked += Apart)
        {
            if (Volatile.Read(ref all[place]) is null && Interlocked.CompareExchange(ref all[place], one, null) is null)
                return;
            place = place + Apart == all.Length ? 0 : place + Apart;
        }

        // More threads at once than processors: it is the collector's
    }
}
