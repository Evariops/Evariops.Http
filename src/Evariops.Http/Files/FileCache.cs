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
    }

    /// <summary>
    /// The times of a file move by steps of a few milliseconds: written twice within one, it looks the same. One that changed this recently is read
    /// again until it has been left alone.
    /// </summary>
    private const long Unsettled = 100 * TimeSpan.TicksPerMillisecond;

    private readonly Lock _gate = new(); // of what is added and removed. Who reads a file that is there never waits for it

    /// <summary>One of these is held while a file is read, by the hash of its path: of many that ask for the same one, all but the first find it in memory. They wait for no longer than it takes to read it.</summary>
    private readonly Lock[] _loading = [.. Enumerable.Range(0, 64).Select(static _ => new Lock())];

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

    /// <summary>The bytes that it holds at most. When it is given less than it holds, what is too much leaves at once, the files that nobody has asked for since the longest time first.</summary>
    public long Capacity
    {
        get => Volatile.Read(ref _capacity);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_gate)
            {
                Volatile.Write(ref _capacity, value);
                MakeRoom(0);
            }
        }
    }

    /// <summary>The size of the largest file that it keeps.</summary>
    public int MostPerFile { get; }

    /// <summary>The bytes that it holds now: those of the files, of their names, and what it takes to find them.</summary>
    public long HeldBytes => Volatile.Read(ref _held);

    /// <summary>The files that it holds now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _files.Count;
        }
    }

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
        if (_files.Find(hash, now) is not null)
            return true;
        if (!MayKeep(path, now) || HeldBytes + KeptFile.CostOf(path.Length, (long)now.Size) > Capacity)
            return false; // not even read
        return Load(path, hash, mayWait: true, out KeptFile? file, out bool isSettled) == Found.Contents && isSettled && Keep(file!, mayEvict: false);
    }

    /// <summary>Gives up the contents of a file. It is read again if somebody asks for it: this is for the memory that it takes.</summary>
    /// <param name="path">Its path.</param>
    /// <returns>Whether it was there.</returns>
    public bool Remove(string path)
    {
        byte[] name = FileNames.KeyOf(path);
        lock (_gate)
        {
            if (_files.Find(FileTable.HashOf(name), name) is not { } file)
                return false;
            Drop(file);
            return true;
        }
    }

    /// <summary>Gives up all of them. What is being sent is sent whole.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            while (_files.Count > 0)
                Drop(_order.First());
        }
    }

    /// <summary>A file as it is on the disk now. It is read on the caller's thread, the first time and after each change.</summary>
    /// <param name="path">Its path, in UTF-8, without a 0: the kernel would read no further.</param>
    /// <param name="variantOf">When it is the variant of another file, the path of that one: that there is none is remembered with it. Empty otherwise.</param>
    /// <param name="cameBefore">When who asks for it had done so (<see cref="Hosting.ConnectionWatch.CameBefore"/>): what the disk was found to have after that is what it is given.</param>
    /// <param name="mayWait">Whether that thread may wait for the disk: a ring's may not.</param>
    /// <param name="file">Its contents, when that is what was found. Nobody changes them any more: a response may be sent from them while the file is replaced, or leaves.</param>
    internal Found Find(ReadOnlySpan<byte> path, ReadOnlySpan<byte> variantOf, long cameBefore, bool mayWait, out KeptFile? file)
    {
        int hash = FileTable.HashOf(path);
        if (_files.Find(hash, path) is { } kept && kept.WasSoAt >= cameBefore)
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
        lock (_loading[hash & (_loading.Length - 1)])
        {
            if (TryGive(path, hash, now, asked, out file))
                return Found.Contents; // somebody else has read it meanwhile
            Found found = Load(path, hash, mayWait, out file, out bool isSettled);
            if (found == Found.Contents)
            {
                Interlocked.Increment(ref _misses);
                file!.WasSoAt = asked;
                if (isSettled)
                    Keep(file!, mayEvict: true);
            }

            return found;
        }
    }

    private bool TryGive(ReadOnlySpan<byte> path, int hash, in FileIdentity now, long asked, out KeptFile? file)
    {
        file = _files.Find(hash, now);
        if (file is null)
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

    /// <summary>Whether it is kept: it may be larger than all there is, or find no room if no other may leave.</summary>
    private bool Keep(KeptFile file, bool mayEvict)
    {
        long cost = file.Cost;
        lock (_gate)
        {
            KeptFile? former = _files.Find(file.Hash, file.Path);
            if (former is not null && former.Identity == file.Identity)
                return true; // somebody else read it at the same time
            if (cost > _capacity || (!mayEvict && _held - (former?.Cost ?? 0) + cost > _capacity))
                return false;
            if (former is not null)
                Drop(former);
            MakeRoom(cost);
            file.UsedAt = Now;
            Volatile.Write(ref _turn, file.UsedAt + 1);
            _files.Add(file);
            _order.Add(file);
            Volatile.Write(ref _held, _held + cost);
            return true;
        }
    }

    /// <summary>For <paramref name="cost"/> bytes more, which is no more than all there is. The gate is held.</summary>
    private void MakeRoom(long cost)
    {
        while (_held + cost > _capacity)
        {
            Drop(_order.First());
            Volatile.Write(ref _evictions, _evictions + 1);
        }
    }

    /// <summary>Whoever reads it has it still. The gate is held.</summary>
    private void Drop(KeptFile file)
    {
        _files.Remove(file);
        _order.Remove(file);
        Volatile.Write(ref _held, _held - file.Cost);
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
