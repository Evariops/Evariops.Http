namespace Evariops.Http.Files;

/// <summary>
/// The files that are kept, by their paths. Each is its own link of the chain where it is: one that is looked for is found in as few places of the memory as can be, which is what a request waits for when there
/// are many. Who looks for one takes no lock.
/// </summary>
/// <remarks>
/// One thread at a time adds and removes. Who reads meanwhile may miss a file that is there, while the table grows: it then reads that file from the disk. It never gets another.
/// </remarks>
internal sealed class FileTable
{
    private const int Fewest = 256;

    private KeptFile?[] _places = new KeptFile?[Fewest]; // a power of two, with one file for each at most on average

    private int _count;

    /// <summary>How many there are. Any thread.</summary>
    public int Count => Volatile.Read(ref _count);

    public static int HashOf(ReadOnlySpan<byte> path) => FileNames.HashOf(path, OperatingSystem.IsWindows());

    /// <summary>
    /// The file of a path, if it is still the one that was read. Its path is not looked at: what has the same identity has the same bytes, by whatever name.
    /// </summary>
    public KeptFile? Find(int hash, in FileIdentity identity)
    {
        KeptFile?[] places = Volatile.Read(ref _places);
        KeptFile? file = Volatile.Read(ref places[hash & (places.Length - 1)]);
        while (file is not null && (file.Hash != hash || file.Identity != identity))
            file = file.Next;
        return file;
    }

    /// <summary>The file of a path, whether it is still what the disk has or not.</summary>
    public KeptFile? Find(int hash, ReadOnlySpan<byte> path)
    {
        KeptFile?[] places = Volatile.Read(ref _places);
        KeptFile? file = Volatile.Read(ref places[hash & (places.Length - 1)]);
        while (file is not null && (file.Hash != hash || !FileNames.AreSame(path, file.Path, OperatingSystem.IsWindows())))
            file = file.Next;
        return file;
    }

    /// <summary>One more, whose path is not there.</summary>
    public void Add(KeptFile file)
    {
        if (++_count > _places.Length)
            Grow();
        Put(_places, file);
    }

    /// <summary>One less. Who is looking at it goes on from there.</summary>
    public void Remove(KeptFile file)
    {
        _count--;
        ref KeptFile? place = ref _places[file.Hash & (_places.Length - 1)];
        while (place != file)
            place = ref place!.Next;
        Volatile.Write(ref place, file.Next);
    }

    private void Grow()
    {
        var places = new KeptFile?[_places.Length * 2];
        foreach (KeptFile? first in _places)
        {
            for (KeptFile? file = first, next; file is not null; file = next)
            {
                next = file.Next;
                Put(places, file); // who reads the former chain goes on in the new one: it ends too
            }
        }

        Volatile.Write(ref _places, places);
    }

    private static void Put(KeptFile?[] places, KeptFile file)
    {
        ref KeptFile? place = ref places[file.Hash & (places.Length - 1)];
        Volatile.Write(ref file.Next, place);
        Volatile.Write(ref place, file);
    }
}
