using System.Runtime.CompilerServices;

namespace Evariops.Http.Quic;

/// <summary>Numbers, as the rows that they make: from the first up to one that is not among them. They are in order, and no two touch.</summary>
internal sealed class Ranges
{
    private (long Start, long End)[] _all = new (long, long)[4];

    public int Count { get; private set; }

    /// <summary>One of the rows. What lies behind the last is of rows that are there no more.</summary>
    public (long Start, long End) this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return _all[index];
        }
    }

    /// <summary>From how many rows on they take memory that is not to be left where nothing is.</summary>
    public const int Many = 16;

    /// <summary>Whether all these are among them.</summary>
    public bool Has(long start, long end)
    {
        for (int i = Count - 1; i >= 0; i--)
        {
            if (_all[i].Start <= start)
                return end <= _all[i].End;
        }

        return false;
    }

    public void Add(long start, long end)
    {
        if (start >= end)
            return;
        int at = Count; // behind all those that end before it: most come at the end
        while (at > 0 && _all[at - 1].End >= start)
            at--;
        int next = at; // the first that begins behind it
        while (next < Count && _all[next].Start <= end)
        {
            start = Math.Min(start, _all[next].Start);
            end = Math.Max(end, _all[next].End);
            next++;
        }

        if (next == at)
        {
            if (Count == _all.Length)
                Array.Resize(ref _all, 2 * Count);
            Array.Copy(_all, at, _all, at + 1, Count - at);
            Count++;
        }
        else if (next > at + 1)
        {
            Array.Copy(_all, next, _all, at + 1, Count - next);
            Count -= next - at - 1;
        }

        _all[at] = (start, end);
    }

    /// <summary>Takes out all that is below.</summary>
    public void RemoveBelow(long number)
    {
        int gone = 0;
        while (gone < Count && _all[gone].End <= number)
            gone++;
        Count -= gone;
        Array.Copy(_all, gone, _all, 0, Count);
        if (Count > 0 && _all[0].Start < number)
            _all[0].Start = number;
    }

    /// <summary>Takes these out.</summary>
    public void Remove(long start, long end)
    {
        for (int i = Count - 1; i >= 0 && start < end && _all[i].End > start; i--)
        {
            (long first, long behind) = _all[i];
            if (first >= end)
                continue;
            if (first < start && behind > end) // it is cut in two
            {
                _all[i].End = start;
                Add(end, behind);
                return;
            }

            if (first < start)
            {
                _all[i].End = start;
            }
            else if (behind > end)
            {
                _all[i].Start = end;
            }
            else
            {
                Count--;
                Array.Copy(_all, i + 1, _all, i, Count - i);
            }
        }
    }

    /// <summary>Takes out so many of the first ones.</summary>
    public void RemoveFirst(long count)
    {
        _all[0].Start += count;
        if (_all[0].Start < _all[0].End)
            return;
        Count--;
        Array.Copy(_all, 1, _all, 0, Count);
    }

    public void Clear() => Count = 0;
}
