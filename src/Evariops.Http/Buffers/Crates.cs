namespace Evariops.Http.Buffers;

/// <summary>
/// What waits to serve again, for one thread at a time: the last that was given is the first to be had, for it is still in the processor's cache. Who gives more than it takes, as a thread that sends what others have written,
/// passes them on by the crate, by one atomic operation for all that are in it, to those that take more than they give.
/// </summary>
/// <param name="perCrate">How many go together. Two crates are kept at the most.</param>
/// <param name="shelf">Where they are passed on, which those have in common that pass them to each other.</param>
internal sealed class Crates<T>(int perCrate, Shelf<Crates<T>.Place[]> shelf) where T : class
{
    /// <summary>One of a crate. In an array of the things themselves, .NET looks at what each of them is before it is put there.</summary>
    public struct Place
    {
        public T? One;
    }

    private Place[] _crate = new Place[perCrate], _other = new Place[perCrate]; // the other is full, or empty
    private int _count;
    private bool _isOtherFull;

    /// <summary>One, or null: there is none left, here or on the shelf.</summary>
    public T? Take()
    {
        if (_count == 0 && !Refill())
            return null;
        ref Place place = ref _crate[--_count];
        T? one = place.One;
        place.One = null;
        return one;
    }

    public void Give(T one)
    {
        if (_count == _crate.Length)
            MakeRoom();
        _crate[_count++].One = one;
    }

    private bool Refill()
    {
        if (!_isOtherFull)
        {
            if (shelf.Take() is not { } full)
                return false;
            _other = full;
        }

        (_crate, _other) = (_other, _crate);
        (_count, _isOtherFull) = (_crate.Length, false);
        return true;
    }

    private void MakeRoom()
    {
        if (_isOtherFull)
        {
            shelf.TryPut(_other); // or it is the collector's, with all that is in it
            _other = new Place[perCrate];
        }

        (_crate, _other) = (_other, _crate);
        (_count, _isOtherFull) = (0, true);
    }
}
