using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>
/// The contents of small files, kept in memory once they were read, for a server that sends the same ones again and again. They follow the disk:
/// each time one is asked for, the kernel is asked whether it is still the file that was read, one system call instead of the five that open it,
/// measure it, read it and close it. A file that was replaced, written to or removed is never given as it was.
/// </summary>
/// <remarks>
/// What it gives is never changed: a response may be sent from it while the file is replaced. Its bytes are read on the caller's thread, the first
/// time and after each change. Any thread, several at once.
/// </remarks>
internal sealed class FileCache
{
    private sealed class Entry(byte[] path, int hash, FileIdentity identity, byte[] contents, Entry? next)
    {
        public readonly byte[] Path = path;
        public readonly int Hash = hash;
        public readonly FileIdentity Identity = identity;
        public readonly byte[] Contents = contents;
        public readonly Entry? Next = next; // in the same place of the table
    }

    /// <summary>
    /// The times of a file move by steps of a few milliseconds: written twice within one, it looks the same. One that changed this recently is read
    /// again until it has been left alone.
    /// </summary>
    private const long Unsettled = 100 * TimeSpan.TicksPerMillisecond;

    private const int Places = 1024;
    private readonly Entry?[] _places = new Entry?[Places]; // a chain that is never changed: another takes its place
    private readonly long _capacity;
    private readonly int _mostPerFile;
    private long _held;

    /// <summary>Makes an empty cache.</summary>
    /// <param name="capacity">The bytes it holds at most: 64 MiB by default. Past that, it starts again from nothing.</param>
    /// <param name="mostPerFile">The size from which on a file is not kept: 1 MiB by default.</param>
    public FileCache(long capacity = 64 << 20, int mostPerFile = 1 << 20)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(mostPerFile);
        _capacity = capacity;
        _mostPerFile = mostPerFile;
    }

    /// <summary>The bytes it holds now.</summary>
    public long HeldBytes => Volatile.Read(ref _held);

    /// <summary>
    /// The contents of a file as it is on the disk now. False when there is no such file, or none that can be read or kept: a directory, a file
    /// larger than what is kept.
    /// </summary>
    /// <param name="path">Its path, in UTF-8.</param>
    /// <param name="contents">Its bytes, which nobody changes any more.</param>
    public bool TryRead(ReadOnlySpan<byte> path, out ReadOnlyMemory<byte> contents)
    {
        contents = default;
        if (path.IsEmpty || path.Contains((byte)0) || !FileIdentity.TryRead(path, out FileIdentity now))
            return false;
        int hash = HashOf(path);
        for (Entry? entry = Volatile.Read(ref _places[hash & (Places - 1)]); entry is not null; entry = entry.Next)
        {
            if (entry.Hash != hash || !path.SequenceEqual(entry.Path))
                continue;
            if (entry.Identity != now)
                break;
            contents = entry.Contents;
            return true;
        }

        return TryLoad(path, hash, out contents);
    }

    private static int HashOf(ReadOnlySpan<byte> path)
    {
        var hash = new HashCode();
        hash.AddBytes(path);
        return hash.ToHashCode();
    }

    private bool TryLoad(ReadOnlySpan<byte> path, int hash, out ReadOnlyMemory<byte> contents)
    {
        contents = default;
        byte[] bytes;
        FileIdentity before, after;
        try
        {
            using SafeFileHandle file = File.OpenHandle(Encoding.UTF8.GetString(path));
            if (!FileIdentity.TryRead(file, out before) || before.Size > (ulong)_mostPerFile)
                return false;
            bytes = new byte[before.Size];
            int read = 0;
            while (read < bytes.Length && RandomAccess.Read(file, bytes.AsSpan(read), read) is > 0 and var more)
                read += more;
            if (read < bytes.Length)
                bytes = bytes[..read]; // it was cut meanwhile
            if (!FileIdentity.TryRead(file, out after))
                return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        contents = bytes;
        DateTime changed = DateTime.UnixEpoch.AddSeconds(Math.Max(after.Changed, after.Modified)).AddTicks(Math.Max(after.ChangedNanoseconds, after.ModifiedNanoseconds) / 100);
        if (before == after && DateTime.UtcNow.Ticks - changed.Ticks > Unsettled) // otherwise someone is writing to it
            Keep(new(path.ToArray(), hash, after, bytes, null));
        return true;
    }

    private void Keep(Entry added)
    {
        int length = added.Contents.Length;
        if (Interlocked.Add(ref _held, length) > _capacity)
        {
            for (int i = 0; i < Places; i++)
                Release(Interlocked.Exchange(ref _places[i], null)); // whoever reads one of them has it still
            if (Volatile.Read(ref _held) > _capacity)
            {
                Interlocked.Add(ref _held, -length); // too large, or others came at the same time
                return;
            }
        }

        ref Entry? place = ref _places[added.Hash & (Places - 1)];
        Entry? seen = Volatile.Read(ref place);
        while (true)
        {
            Entry? kept = null;
            long replaced = 0;
            for (Entry? entry = seen; entry is not null; entry = entry.Next)
            {
                if (entry.Hash == added.Hash && entry.Path.AsSpan().SequenceEqual(added.Path))
                    replaced += entry.Contents.Length;
                else
                    kept = new(entry.Path, entry.Hash, entry.Identity, entry.Contents, kept);
            }

            Entry? now = Interlocked.CompareExchange(ref place, new(added.Path, added.Hash, added.Identity, added.Contents, kept), seen);
            if (now == seen)
            {
                Interlocked.Add(ref _held, -replaced);
                return;
            }

            seen = now;
        }
    }

    private void Release(Entry? entries)
    {
        long bytes = 0;
        for (; entries is not null; entries = entries.Next)
            bytes += entries.Contents.Length;
        Interlocked.Add(ref _held, -bytes);
    }
}
