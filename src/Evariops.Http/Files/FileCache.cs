using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>
/// The contents of small files, kept in memory once they were read, for a server that sends the same ones again and again. It never holds more than it is told to: one more file, and those that nobody has
/// asked for since the longest time leave. One may serve several directories (<see cref="StaticFiles.Of"/>), and be looked at and changed while it serves.
/// </summary>
/// <remarks>
/// What it has follows the disk: each time a file is asked for, the kernel is asked whether it is still the one that was read, one system call instead of the five that open it, measure it, read it and close
/// it. It is asked once for all the requests that had come by then. A file that was replaced, written to or removed is never given as it was to who asks after that: nothing here is needed for it. On Windows, one that somebody writes to is seen to have changed once they close it. Any thread,
/// several at once.
/// </remarks>
public sealed class FileCache
{
    /// <summary>What <see cref="Find"/> found.</summary>
    internal enum Found
    {
        /// <summary>There is no such file, or it is none: a directory, for one.</summary>
        Nothing,

        /// <summary>Its contents.</summary>
        Contents,

        /// <summary>A file that is not for here: too large, or one that cannot be opened. Whoever opens it sees why.</summary>
        File,

        /// <summary>One that a disk has to bring, for who may not wait for it. Once it is in the system's cache, it can be asked for again.</summary>
        OnDisk,

        /// <summary>One that somebody else reads at this moment. It is to be asked for again once he has.</summary>
        Coming,
    }

    /// <summary>
    /// The times of a file move by steps of a few milliseconds: written twice within one, it looks the same. One that changed this recently is read
    /// again until it has been left alone.
    /// </summary>
    private const long Unsettled = 100 * TimeSpan.TicksPerMillisecond;

    private readonly Lane _lane = new(); // of what is added and removed. Who looks for a file has nothing to do with it

    /// <summary>A file that somebody reads, for those who want it too: it comes into memory once, and not once for each of them.</summary>
    private sealed class Reading(byte[] path)
    {
        public readonly byte[] Path = path;

        /// <summary>It is read. False: it was not for here, and each of them reads it himself.</summary>
        public readonly TaskCompletionSource<bool> IsOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Reading?[] _readings = new Reading?[64]; // by the hash of the path. Of two that have the same place, one is nobody's to wait for

    private readonly FileTable _files = new();
    private readonly RecencyOrder _order = new();
    private long _capacity, _held, _misses, _evictions, _turn;
    private readonly Tally _hits = new();

    /// <summary>
    /// When a file is asked for, for the order in which they leave: by the second, and by those kept since. No clock is read, and each file that is kept makes a moment of its own: what matters is who was
    /// asked for before it, and who after.
    /// </summary>
    private long Now => Math.Max(Volatile.Read(ref _turn), Clock.Now.Number << 20);

    /// <summary>Makes an empty cache.</summary>
    /// <param name="capacity">The bytes that it holds at most: 64 MiB by default. With 0 it keeps nothing.</param>
    /// <param name="mostPerFile">The size of the largest file that it keeps: 1 MiB by default. A larger one is read each time, piece by piece as its client takes it.</param>
    public FileCache(long capacity = 64 << 20, int mostPerFile = 1 << 20)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ArgumentOutOfRangeException.ThrowIfNegative(mostPerFile);
        _capacity = capacity;
        MostPerFile = Math.Min(mostPerFile, Array.MaxLength);
    }

    /// <summary>The bytes that it holds at most. When it is given less than it holds, what is too much leaves at once, the files that nobody has asked for since the longest time first: or a moment later, by the thread that puts one there just then.</summary>
    public long Capacity
    {
        get => Volatile.Read(ref _capacity);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _capacity, value);
            _lane.Do(static c => c.MakeRoom(), this);
        }
    }

    /// <summary>The size of the largest file that it keeps.</summary>
    public int MostPerFile { get; }

    /// <summary>The bytes that it holds now: those of the files, of their names, and what it takes to find them.</summary>
    public long HeldBytes => Volatile.Read(ref _held);

    /// <summary>The files that it holds now.</summary>
    public int Count => _files.Count;

    /// <summary>How many times a file was asked for and was there, since the beginning, but for a few when more than 64 threads ask.</summary>
    public long Hits => _hits.Sum;

    /// <summary>How many times one had to be read, as it was not there or had changed. Those too large to be kept are not counted, nor are those that do not exist.</summary>
    public long Misses => Volatile.Read(ref _misses);

    /// <summary>How many files left so that others had room. When this goes up as fast as <see cref="Misses"/>, what is asked for does not fit.</summary>
    public long Evictions => Volatile.Read(ref _evictions);

    /// <summary>
    /// Reads a file, or all those below a directory, before somebody asks for them. No other leaves for them: those that have no room are left out, as are those too large to be kept, those that cannot be read,
    /// and those written to within the last tenth of a second. Links to files are followed, links to directories are not.
    /// </summary>
    /// <param name="path">The path of the file or of the directory.</param>
    /// <returns>How many of these files are kept now.</returns>
    /// <exception cref="FileNotFoundException">There is neither a file nor a directory of that name.</exception>
    public int Preload(string path)
    {
        path = FileNames.Whole(path);
        if (!Directory.Exists(path))
            return File.Exists(path) ? Preload(Encoding.UTF8.GetBytes(path)) ? 1 : 0 : throw new FileNotFoundException("There is neither a file nor a directory of that name.", path);
        int count = 0;
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }; // hidden ones are served too
        foreach (string file in new FileSystemEnumerable<string>(path, static (ref entry) => entry.ToFullPath(), all)
        {
            ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            ShouldRecursePredicate = static (ref entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0, // one may lead back to where it is
        })
        {
            count += Preload(Encoding.UTF8.GetBytes(file)) ? 1 : 0;
        }

        return count;
    }

    private bool Preload(byte[] path)
    {
        if (!FileIdentity.TryRead(path, out FileIdentity now))
            return false;
        int hash = FileTable.HashOf(path);
        if (_files.Find(hash, now) is { IsGone: false })
            return true;
        if (_files.Find(hash, path) is not null)
            Remove(path); // what it was is nobody's any more, and is not to keep this one out
        if (!MayKeep(path, now) || HeldBytes + KeptFile.CostOf(path.Length, (long)now.Size) > Capacity)
            return false; // not even read
        if (Load(path, hash, mayWait: true, out KeptFile? file, out bool isSettled) != Found.Contents || !isSettled)
            return false;
        if (!TryHold(file!.Cost))
            return false;
        _lane.Do(static one => one.Cache.PutHeld(one.File), new Preloaded(this, file)); // it has its room, whoever puts it there
        return true;
    }

    private sealed record Preloaded(FileCache Cache, KeptFile File);

    /// <summary>Gives up the contents of a file. It is read again if somebody asks for it: this is for the memory that it takes.</summary>
    /// <param name="path">Its path.</param>
    /// <returns>Whether it was there. While another thread puts files there, one may not be seen: it is given up all the same.</returns>
    public bool Remove(string path) => Remove(FileNames.KeyOf(path));

    private bool Remove(byte[] name)
    {
        bool wasThere = _files.Find(FileTable.HashOf(name), name) is { } file && GiveUp(file); // nobody finds it from here on
        _lane.Do(static one => one.Cache.Drop(one.Name), new Removed(this, name));
        return wasThere;
    }

    private sealed record Removed(FileCache Cache, byte[] Name);

    /// <summary>Gives up all of them, as <see cref="Capacity"/> does when there is less. What is being sent is sent whole.</summary>
    public void Clear() => _lane.Do(static c =>
    {
        while (c._files.Count > 0)
            c.Drop(c._order.First());
    }, this);

    /// <summary>A file as it is on the disk now. It is read on the caller's thread, the first time and after each change.</summary>
    /// <param name="path">Its path, in UTF-8, without a 0: the kernel would read no further.</param>
    /// <param name="variantOf">When it is the variant of another file, the path of that one: that there is none is remembered with it. Empty otherwise.</param>
    /// <param name="cameBefore">When who asks for it had done so (<see cref="ExchangeCore.CameBefore"/>): what the disk was found to have after that is what it is given.</param>
    /// <param name="mayWait">Whether that thread may wait for the disk: a ring's may not.</param>
    /// <param name="file">Its contents, when that is what was found. Nobody changes them any more: a response may be sent from them while the file is replaced, or leaves.</param>
    internal Found Find(ReadOnlySpan<byte> path, ReadOnlySpan<byte> variantOf, long cameBefore, bool mayWait, out KeptFile? file) =>
        FindOrJoin(path, variantOf, cameBefore, mayWait, joins: false, out file, out _);

    /// <summary>The same, for who can do something else while another reads it (<see cref="Found.Coming"/>). Told not to join, he reads it too.</summary>
    /// <returns>And in <paramref name="reading"/>, when somebody reads it: what is over once he has, and says whether to join again then, if it is to be read once more.</returns>
    internal Found FindOrJoin(ReadOnlySpan<byte> path, ReadOnlySpan<byte> variantOf, long cameBefore, bool mayWait, bool joins, out KeptFile? file, out Task<bool>? reading)
    {
        reading = null;
        int hash = FileTable.HashOf(path);
        if (_files.Find(hash, path) is { IsGone: false } kept && kept.WasSoAt >= cameBefore)
        {
            Use(file = kept);
            return Found.Contents;
        }

        file = null;
        KeptFile? whole = variantOf.IsEmpty ? null : _files.Find(FileTable.HashOf(variantOf), variantOf);
        if (whole is not null && whole.HadNoVariantAt >= cameBefore)
            return Found.Nothing;
        long asked = Stopwatch.GetTimestamp();
        if (!FileIdentity.TryRead(path, out FileIdentity now))
        {
            whole?.HadNoVariantAt = asked;
            return Found.Nothing;
        }

        if (TryGive(path, hash, now, asked, out file))
            return Found.Contents;
        if (!MayKeep(path, now))
            return Found.File;
        if (!joins)
            return Read(path, hash, asked, mayWait, out file, out _);

        ref Reading? place = ref _readings[hash & (_readings.Length - 1)];
        Reading? own = null;
        if ((Volatile.Read(ref place) ?? Interlocked.CompareExchange(ref place, own = new Reading(path.ToArray()), null)) is { } other)
        {
            if (!path.SequenceEqual(other.Path))
                return Read(path, hash, asked, mayWait, out file, out _);
            reading = other.IsOver.Task;
            return Found.Coming;
        }

        bool joinsAgain = true;
        try
        {
            return TryGive(path, hash, now, asked, out file) ? Found.Contents : Read(path, hash, asked, mayWait, out file, out joinsAgain); // somebody else may have read it just before
        }
        finally
        {
            Volatile.Write(ref place, null);
            own!.IsOver.SetResult(joinsAgain);
        }
    }

    /// <summary>Reads a file for who asks, and keeps it. Tells whether those who want it too find it here now, or are to have it read by one of them: otherwise it is not for here.</summary>
    private Found Read(ReadOnlySpan<byte> path, int hash, long asked, bool mayWait, out KeptFile? file, out bool joinsAgain)
    {
        Found found = Load(path, hash, mayWait, out file, out bool isSettled);
        joinsAgain = found == Found.OnDisk;
        if (found != Found.Contents)
            return found;
        Interlocked.Increment(ref _misses);
        file!.WasSoAt = asked;
        if (isSettled && _lane.TryEnter(out Lane.Turn turn)) // or else somebody puts another one there: this one is kept the next time that it is asked for
        {
            using (turn)
                joinsAgain = Keep(file);
        }

        return found;
    }

    private bool TryGive(ReadOnlySpan<byte> path, int hash, in FileIdentity now, long asked, out KeptFile? file)
    {
        file = _files.Find(hash, now);
        if (file is null or { IsGone: true })
            return false;
        if (path.SequenceEqual(file.Path)) // and not another name of the same file, of which nothing was asked
            file.WasSoAt = asked;
        Use(file);
        return true;
    }

    private void Use(KeptFile file)
    {
        file.Use(Now);
        _hits.Add();
    }

    private bool MayKeep(ReadOnlySpan<byte> path, in FileIdentity file) => file.Size <= (ulong)MostPerFile && KeptFile.CostOf(path.Length, (long)file.Size) <= Capacity;

    /// <summary>Reads a file. One that is not settled is not to be kept: somebody is writing to it.</summary>
    private Found Load(ReadOnlySpan<byte> path, int hash, bool mayWait, out KeptFile? file, out bool isSettled)
    {
        file = null;
        isSettled = false;
        using OpenFile source = OpenFile.TryOpen(Encoding.UTF8.GetString(path));
        if (!source.IsOpen || !FileIdentity.TryRead(source.Handle, out FileIdentity before) || !MayKeep(path, before))
            return Found.File; // it cannot be opened, or was removed or replaced meanwhile
        int size = (int)before.Size;
        byte last = 0;
        if (!mayWait && size > 64 * 1024 && source.TryRead(size - 1, new Span<byte>(ref last)) < 0)
            return Found.OnDisk; // before there is memory for a large one, that would be for nothing
        byte[] bytes = new byte[size];
        int read = 0;
        try
        {
            while (read < size)
            {
                int more = source.TryRead(read, bytes.AsSpan(read));
                if (more < 0)
                {
                    if (!mayWait)
                        return Found.OnDisk;
                    more = RandomAccess.Read(source.Handle, bytes.AsSpan(read), read);
                }

                if (more == 0)
                    break; // it was cut meanwhile
                read += more;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Found.File;
        }

        if (read < size)
            bytes = bytes[..read];
        if (!FileIdentity.TryRead(source.Handle, out FileIdentity after))
            return Found.File;
        file = new KeptFile(path.ToArray(), hash, after, bytes);
        isSettled = before == after && IsSettled(after);
        return Found.Contents;
    }

    private static bool IsSettled(in FileIdentity file)
    {
        (long now, long changed) = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks, Math.Max(file.Changed, file.Modified));
        long second = now / TimeSpan.TicksPerSecond;
        return changed < second - 1 // whatever year it is of: some file systems have more of them than .NET
            || (changed <= second && now - changed * TimeSpan.TicksPerSecond - Math.Max(file.ChangedNanoseconds, file.ModifiedNanoseconds) / TimeSpan.NanosecondsPerTick > Unsettled);
    }

    // ---- What is added and removed: in the lane, but for these two ----------------------------------------------

    /// <summary>Takes room for so many bytes, if there is. It is for a file that is put there then.</summary>
    private bool TryHold(long cost)
    {
        long held;
        do
        {
            held = Volatile.Read(ref _held);
            if (held + cost > Volatile.Read(ref _capacity))
                return false;
        }
        while (Interlocked.CompareExchange(ref _held, held + cost, held) != held);
        return true;
    }

    /// <summary>Nobody finds this file any more, and its room is another's. Whoever reads it has it still. False: that was done before.</summary>
    private bool GiveUp(KeptFile file)
    {
        if (!file.TryGo())
            return false;
        Interlocked.Add(ref _held, -file.Cost);
        return true;
    }

    private void Drop(KeptFile file)
    {
        GiveUp(file);
        _files.Remove(file);
        _order.Remove(file);
    }

    private void Drop(byte[] path)
    {
        if (_files.Find(FileTable.HashOf(path), path) is { } file)
            Drop(file);
    }

    private void Evict()
    {
        Drop(_order.First());
        Volatile.Write(ref _evictions, _evictions + 1);
    }

    /// <summary>There may be less than it holds.</summary>
    private void MakeRoom()
    {
        while (Volatile.Read(ref _held) > Volatile.Read(ref _capacity) && _files.Count > 0)
            Evict();
    }

    /// <summary>Whether there is one of that path that is as new. One that is not leaves.</summary>
    private bool IsThere(KeptFile file)
    {
        if (_files.Find(file.Hash, file.Path) is not { } former)
            return false;
        if (!former.IsGone && former.Identity == file.Identity)
            return true;
        Drop(former);
        return false;
    }

    /// <summary>Keeps a file that somebody has asked for: others leave for it. False: it is larger than all there is.</summary>
    private bool Keep(KeptFile file)
    {
        if (IsThere(file))
            return true; // somebody else has read it at the same time
        if (file.Cost > Capacity)
            return false;
        while (!TryHold(file.Cost))
        {
            if (_files.Count == 0)
                return false; // what is being put there has all the room
            Evict();
        }

        Put(file);
        return true;
    }

    /// <summary>Keeps one that has its room already.</summary>
    private void PutHeld(KeptFile file)
    {
        if (IsThere(file))
            Interlocked.Add(ref _held, -file.Cost);
        else
            Put(file);
        MakeRoom(); // there may be less than when it was given it
    }

    private void Put(KeptFile file)
    {
        file.UsedAt = Now;
        Volatile.Write(ref _turn, file.UsedAt + 1);
        _files.Add(file);
        _order.Add(file);
    }

    /// <summary>
    /// A count that every thread adds to, on each request: each in a place of its own, and they are summed when somebody asks. Past 64 threads some share theirs, and one of two that add at the very same moment
    /// is not counted: a count that is sure makes each request wait, for what is only looked at.
    /// </summary>
    private sealed class Tally
    {
        private const int Places = 64, Apart = 16; // two lines of the processor's cache, which are fetched together

        private readonly long[] _counts = new long[(Places + 1) * Apart]; // the first place is left alone: the length of the array is beside it

        public void Add() => _counts[(Environment.CurrentManagedThreadId & (Places - 1)) * Apart + Apart]++;

        public long Sum
        {
            get
            {
                long sum = 0;
                for (int i = Apart; i < _counts.Length; i += Apart)
                    sum += Volatile.Read(ref _counts[i]);
                return sum;
            }
        }
    }
}
