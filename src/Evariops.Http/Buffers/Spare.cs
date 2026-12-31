using System.Numerics;

namespace Evariops.Http.Buffers;

/// <summary>
/// What takes long to make, or much memory, and serves one at a time. Whoever takes one has it alone, until it gives it back or lets it go: it is not of a thread, which goes from one request to another whenever one of
/// them waits, and nothing that two have at once can be had here. Those that wait are kept by processor, so that two of them have nothing in common. Any thread.
/// </summary>
/// <param name="make">Makes another, when there is none.</param>
/// <param name="most">How many wait, at the most, for each processor.</param>
internal sealed class Spare<T>(Func<T> make, int most) where T : class
{
    private const int MostPlaces = 64;

    private sealed class Place(int most)
    {
        public T? First; // which is had without a lock, and is enough for most
        public readonly Lock Hold = new();
        public readonly T?[] Items = new T?[most - 1];
        public int Count;
    }

    private readonly Place?[] _places = new Place?[Math.Min((int)BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount), MostPlaces)];

    private Place Here
    {
        get
        {
            ref Place? place = ref _places[Thread.GetCurrentProcessorId() & (_places.Length - 1)];
            return Volatile.Read(ref place) ?? Interlocked.CompareExchange(ref place, new Place(most), null) ?? place;
        }
    }

    /// <summary>One that nobody else has.</summary>
    public T Take()
    {
        Place place = Here;
        if (place.First is not null && Interlocked.Exchange(ref place.First, null) is { } first)
            return first;
        lock (place.Hold)
        {
            if (place.Count > 0)
            {
                ref T? item = ref place.Items[--place.Count];
                T one = item!;
                item = null;
                return one;
            }
        }

        return make();
    }

    /// <summary>It is used no more: another may have it from now on. One that has failed is not given back.</summary>
    public void Give(T item)
    {
        Place place = Here;
        if (place.First is null && Interlocked.CompareExchange(ref place.First, item, null) is null)
            return;
        lock (place.Hold)
        {
            if (place.Count < place.Items.Length)
                place.Items[place.Count++] = item;
        }
    }
}
