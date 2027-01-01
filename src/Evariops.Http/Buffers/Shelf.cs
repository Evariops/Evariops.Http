namespace Evariops.Http.Buffers;

/// <summary>Places for what nobody uses, that any thread leaves there and any takes, by one atomic operation each. Nobody waits: what finds no place is for the collector.</summary>
internal sealed class Shelf<T>(int places) where T : class
{
    private readonly T?[] _places = new T?[places];

    /// <summary>One that nobody else has, or null: there is none.</summary>
    public T? Take()
    {
        foreach (ref T? place in _places.AsSpan())
        {
            if (Volatile.Read(ref place) is not null && Interlocked.Exchange(ref place, null) is { } one)
                return one;
        }

        return null;
    }

    public bool TryPut(T one)
    {
        foreach (ref T? place in _places.AsSpan())
        {
            if (Volatile.Read(ref place) is null && Interlocked.CompareExchange(ref place, one, null) is null)
                return true;
        }

        return false;
    }

    /// <summary>All that is there is the collector's.</summary>
    public void Clear()
    {
        while (Take() is not null)
        {
        }
    }
}
