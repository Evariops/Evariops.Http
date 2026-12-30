using System.IO.Enumeration;
using System.Text;
using Evariops.Http.Protocol;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>
/// The contents of small files, kept in memory once they were read, for a server that sends the same ones again and again. It never holds more than it is told to: one more file, and those that nobody has
/// asked for since the longest time leave. One may serve several directories (<see cref="StaticFiles.Of"/>), and be looked at and changed while it serves.
/// </summary>
/// <remarks>
/// What it has follows the disk: each time a file is asked for, the kernel is asked whether it is still the one that was read, one system call instead of the five that open it, measure it, read it and close
/// it. A file that was replaced, written to or removed is never given as it was: nothing here is needed for that. Any thread, several at once.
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
    }

    /// <summary>
    /// The times of a file move by steps of a few milliseconds: written twice within one, it looks the same. One that changed this recently is read
    /// again until it has been left alone.
    /// </summary>
    private const long Unsettled = 100 * TimeSpan.TicksPerMillisecond;

    private readonly Lock _gate = new(); // of what is added and removed. Who reads a file that is there never waits for it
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
        path = Path.GetFullPath(path);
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
        Load(path, hash, out KeptFile? file, out _);
        return file is not null && Keep(file, mayEvict: false);
    }

    /// <summary>Gives up the contents of a file. It is read again if somebody asks for it: this is for the memory that it takes.</summary>
    /// <param name="path">Its path.</param>
    /// <returns>Whether it was there.</returns>
    public bool Remove(string path)
    {
        byte[] name = Encoding.UTF8.GetBytes(Path.GetFullPath(path));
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
    /// <param name="contents">Its bytes, which nobody changes any more: a response may be sent from them while the file is replaced, or leaves.</param>
    internal Found Find(ReadOnlySpan<byte> path, out ReadOnlyMemory<byte> contents)
    {
        contents = default;
        if (!FileIdentity.TryRead(path, out FileIdentity now))
            return Found.Nothing;
        int hash = FileTable.HashOf(path);
        KeptFile? file = _files.Find(hash, now);
        if (file is not null)
        {
            file.Use(Now);
            _hits.Add();
            contents = file.Contents;
            return Found.Contents;
        }

        if (!MayKeep(path, now))
            return Found.File;
        Interlocked.Increment(ref _misses);
        Found found = Load(path, hash, out file, out byte[]? bytes);
        contents = bytes;
        if (file is not null)
            Keep(file, mayEvict: true);
        return found;
    }

    private bool MayKeep(ReadOnlySpan<byte> path, in FileIdentity file) => file.Size <= (ulong)MostPerFile && KeptFile.CostOf(path.Length, (long)file.Size) <= Capacity;

    /// <summary>Reads a file. Its contents may be there without a <paramref name="file"/> to keep: somebody is writing to it.</summary>
    private Found Load(ReadOnlySpan<byte> path, int hash, out KeptFile? file, out byte[]? contents)
    {
        file = null;
        contents = null;
        try
        {
            using SafeFileHandle handle = File.OpenHandle(Encoding.UTF8.GetString(path));
            if (!FileIdentity.TryRead(handle, out FileIdentity before) || !MayKeep(path, before))
                return Found.File; // it was replaced meanwhile
            byte[] bytes = new byte[before.Size];
            int read = 0;
            while (read < bytes.Length && RandomAccess.Read(handle, bytes.AsSpan(read), read) is > 0 and var more)
                read += more;
            if (read < bytes.Length)
                bytes = bytes[..read]; // it was cut meanwhile
            if (!FileIdentity.TryRead(handle, out FileIdentity after))
                return Found.File;
            contents = bytes;
            DateTime changed = DateTime.UnixEpoch.AddSeconds(Math.Max(after.Changed, after.Modified)).AddTicks(Math.Max(after.ChangedNanoseconds, after.ModifiedNanoseconds) / 100);
            if (before == after && DateTime.UtcNow.Ticks - changed.Ticks > Unsettled) // otherwise someone is writing to it
                file = new KeptFile(path.ToArray(), hash, after, bytes);
            return Found.Contents;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Found.Nothing; // it has just been removed
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Found.File;
        }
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
