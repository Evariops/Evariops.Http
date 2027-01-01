using System.Numerics;

namespace Evariops.Http.Hosting;

/// <summary>
/// Those that are there, for who goes through all of them now and then. Each has a place, which it takes as it comes and leaves as it goes by one exchange: nobody waits, and two that do so at once have nothing in common but by
/// chance. Any thread.
/// </summary>
/// <remarks>
/// A place is looked for anywhere, and then anywhere else: next to one that is taken, those that came before have left many that are. When none of some is free there are twice as many places, and never less again: 8 bytes each,
/// and a few for each of the most that there ever were at once.
/// </remarks>
/// <typeparam name="T">Who is there.</typeparam>
internal sealed class Roster<T> where T : class
{
    private const int LogFewest = 8, MostRows = 31 - LogFewest, MostLooks = 16;

    private readonly T?[]?[] _rows = new T?[MostRows][]; // the first has 256 places, and each of the others as many as all before it
    private int _count = 1;                              // of the rows

    public Roster() => _rows[0] = new T?[1 << LogFewest];

    private ref T? At(int place)
    {
        int row = place >> LogFewest == 0 ? 0 : BitOperations.Log2((uint)place) - LogFewest + 1;
        return ref _rows[row]![row == 0 ? place : place - (1 << (LogFewest + row - 1))];
    }

    /// <summary>One more. Gives its place, by which it leaves.</summary>
    public int Add(T one)
    {
        while (true)
        {
            int count = Volatile.Read(ref _count), places = 1 << (LogFewest + count - 1);
            for (int i = 0; i < MostLooks; i++)
            {
                int place = Random.Shared.Next() & (places - 1);
                ref T? at = ref At(place);
                if (Volatile.Read(ref at) is null && Interlocked.CompareExchange(ref at, one, null) is null)
                    return place;
            }

            if (count < MostRows)
                AddRow(count, places);
        }
    }

    private void AddRow(int count, int places)
    {
        if (Volatile.Read(ref _rows[count]) is null)
            Interlocked.CompareExchange(ref _rows[count], new T?[places], null);
        Interlocked.CompareExchange(ref _count, count + 1, count);
    }

    /// <summary>It leaves the place that it was given. False: it had done so.</summary>
    public bool Remove(int place, T one) => Interlocked.CompareExchange(ref At(place), null, one) == one;

    /// <summary>How many places there are, taken or not.</summary>
    public int Places => 1 << (LogFewest + Volatile.Read(ref _count) - 1);

    /// <summary>How many there are now. All places are looked at for that.</summary>
    public int Count => All().Count();

    /// <summary>All that are there from the beginning of this to its end, each once, and maybe some of those that come or go meanwhile.</summary>
    public IEnumerable<T> All()
    {
        for (int row = 0; row < Volatile.Read(ref _count); row++)
        {
            T?[] places = _rows[row]!;
            for (int i = 0; i < places.Length; i++)
            {
                if (Volatile.Read(ref places[i]) is { } one)
                    yield return one;
            }
        }
    }
}
