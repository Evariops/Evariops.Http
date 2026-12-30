namespace Evariops.Http.Files;

/// <summary>
/// Which file leaves first: the one that nobody has asked for since the longest time. Who reads a file writes the time on it, and no more: the order is made when one has to leave, not each time one is
/// read. This is all that knows of it: another rule, that looks at how often a file is asked for, would take its place.
/// </summary>
/// <remarks>
/// A heap, by the time that each had when it was last looked at here. That is never later than the time it has now: the first one whose times are both the same is the oldest of all. One thread at a time.
/// </remarks>
internal sealed class RecencyOrder
{
    /// <summary>
    /// Those that are looked at to find one, at most: after a day without a file that leaves, all of them would have to be put in order again while who asks waits. The oldest of these leaves then: they are those
    /// that were left alone the longest when the order was last made.
    /// </summary>
    public const int MostLooks = 64;

    private KeptFile[] _files = new KeptFile[16];

    public int Count { get; private set; }

    public void Add(KeptFile file)
    {
        if (Count == _files.Length)
            Array.Resize(ref _files, Count * 2);
        file.SeenAt = Volatile.Read(ref file.UsedAt);
        Rise(file, Count++);
    }

    public void Remove(KeptFile file)
    {
        int place = file.Place;
        KeptFile last = _files[--Count];
        _files[Count] = null!;
        if (last == file)
            return;
        if (place > 0 && last.SeenAt < _files[(place - 1) / 2].SeenAt)
            Rise(last, place);
        else
            Sink(last, place);
    }

    /// <summary>The one that is to leave. There is one at least.</summary>
    public KeptFile First()
    {
        KeptFile? oldest = null;
        for (int i = 0; i < MostLooks; i++)
        {
            KeptFile first = _files[0];
            long usedAt = Volatile.Read(ref first.UsedAt);
            if (usedAt <= first.SeenAt)
                return first;
            first.SeenAt = usedAt; // it was asked for since: it goes where it belongs now
            Sink(first, 0);
            if (oldest is null || usedAt < oldest.SeenAt)
                oldest = first;
        }

        return oldest!;
    }

    private void Rise(KeptFile file, int place)
    {
        while (place > 0 && _files[(place - 1) / 2] is var above && file.SeenAt < above.SeenAt)
        {
            Put(above, place);
            place = (place - 1) / 2;
        }

        Put(file, place);
    }

    private void Sink(KeptFile file, int place)
    {
        for (int below; (below = 2 * place + 1) < Count; place = below)
        {
            if (below + 1 < Count && _files[below + 1].SeenAt < _files[below].SeenAt)
                below++;
            if (file.SeenAt <= _files[below].SeenAt)
                break;
            Put(_files[below], place);
        }

        Put(file, place);
    }

    private void Put(KeptFile file, int place)
    {
        _files[place] = file;
        file.Place = place;
    }
}
