using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>A file that a <see cref="FileCache"/> keeps.</summary>
internal sealed class KeptFile(byte[] path, int hash, FileIdentity identity, byte[] contents)
{
    /// <summary>What each takes beside its name and its bytes: this object, the heads of its arrays, its tag and its date, its places where it is looked for. A directory of a million empty files has a cost too.</summary>
    private const int Overhead = 384;

    public readonly byte[] Path = path;
    public readonly byte[] Contents = contents;
    public readonly FileIdentity Identity = identity;
    private readonly byte[] _tag = Validators.TagOf(contents), _date = DateOf(identity);

    /// <summary>That of its path (<see cref="FileTable.HashOf"/>).</summary>
    public readonly int Hash = hash;

    /// <summary>The next one in the same place of the <see cref="FileTable"/>.</summary>
    public KeptFile? Next;

    /// <summary>When it was last asked for: written by whoever reads it, without a lock.</summary>
    public long UsedAt;

    /// <summary>That time as <see cref="RecencyOrder"/> last saw it. Nobody else looks at it.</summary>
    public long SeenAt;

    /// <summary>Its place there.</summary>
    public int Place;

    private int _isGone;

    /// <summary>Whether it was given up. It may be in its place for a moment still, and nobody is to be given it.</summary>
    public bool IsGone => Volatile.Read(ref _isGone) != 0;

    /// <summary>Gives it up. False: somebody else has done so.</summary>
    public bool TryGo() => Interlocked.Exchange(ref _isGone, 1) == 0;

    private long _wasSoAt, _hadNoVariantAt;

    /// <summary>
    /// When the disk was last asked, and had this file by this name: the moment before it was. Whoever asked for it by then may have it. Two threads that say so at once may leave the earlier of both, and the disk is asked
    /// once more.
    /// </summary>
    public long WasSoAt
    {
        get => Volatile.Read(ref _wasSoAt);
        set => Volatile.Write(ref _wasSoAt, value);
    }

    /// <summary>The same of when it had no variant in Brotli beside it.</summary>
    public long HadNoVariantAt
    {
        get => Volatile.Read(ref _hadNoVariantAt);
        set => Volatile.Write(ref _hadNoVariantAt, value);
    }

    /// <summary>What tells it from another version, for the clients that have one.</summary>
    public Validators Validators => new(_tag, _date, Identity.Modified);

    private static byte[] DateOf(in FileIdentity identity)
    {
        Span<byte> date = stackalloc byte[HttpDate.Length];
        return date[..HttpDate.Write(identity.Modified, date)].ToArray();
    }

    public long Cost => CostOf(Path.Length, Contents.Length);

    public static long CostOf(int path, long contents) => Overhead + path + contents;

    /// <summary>It is asked for. The same file by every thread at once: it is written to when that is another time, and only read otherwise.</summary>
    public void Use(long now)
    {
        if (Volatile.Read(ref UsedAt) != now)
            Volatile.Write(ref UsedAt, now);
    }
}
