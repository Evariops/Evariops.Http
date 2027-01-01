namespace Evariops.Http.Buffers;

/// <summary>
/// What clients make the server hold, all connections together: what they send and is not whole, and the responses that they do not take. Each connection has a bound of
/// its own, and there is none to how many there are: past a quarter of the memory that the process may use, nothing more is held, and who asks for it is refused.
/// </summary>
internal static class HeldBytes
{
    /// <summary>The bound, unless a server is told another.</summary>
    public static readonly long Default = Math.Max(16 << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4);

    /// <summary>The bound, and those that the servers that run were told. Nobody changes them: others take their place at once.</summary>
    private sealed class Bound(long most, long[] told)
    {
        public readonly long Most = most;
        public readonly long[] Told = told;
    }

    private static Bound s_bound = new(Default, []);
    private static long s_held;

    /// <summary>What is held now.</summary>
    public static long Now => Volatile.Read(ref s_held);

    /// <summary>A server that starts was told a bound, <see cref="HttpServerLimits.MaxTotalBufferSize"/>. The memory is that of the process, and so is this: of several, the least counts.</summary>
    public static void Limit(long most) => Change(most, static (told, most) => [.. told, most]);

    /// <summary>It has stopped.</summary>
    public static void Forget(long most) => Change(most, static (told, most) =>
    {
        int at = Array.IndexOf(told, most);
        return at < 0 ? told : [.. told[..at], .. told[(at + 1)..]];
    });

    private static void Change(long most, Func<long[], long, long[]> change)
    {
        if (most == Default)
            return;
        Bound before;
        long[] told;
        do
        {
            before = Volatile.Read(ref s_bound);
            told = change(before.Told, most);
        }
        while (Interlocked.CompareExchange(ref s_bound, new Bound(told.Length == 0 ? Default : told.Min(), told), before) != before);
    }

    /// <summary>The bound. Beside the servers, tests alone set it.</summary>
    public static long Most
    {
        get => Volatile.Read(ref s_bound).Most;
        set => Volatile.Write(ref s_bound, new Bound(value, Volatile.Read(ref s_bound).Told));
    }

    /// <summary>Whether little room is left: a client that keeps the server waiting has less time then.</summary>
    public static bool IsShort => Now > Most / 4 * 3;

    /// <summary>So many bytes more are held, if there is room for them. What is refused is never counted, be it for a moment: somebody else would be refused for it, who asks for what there is.</summary>
    public static bool TryTake(long count)
    {
        long held = Now;
        while (count <= Most - held)
        {
            long now = Interlocked.CompareExchange(ref s_held, held + count, held);
            if (now == held)
                return true;
            held = now;
        }

        return false;
    }

    public static void Give(long count) => Interlocked.Add(ref s_held, -count);
}

/// <summary>
/// What one of those that hold has of <see cref="HeldBytes"/>: a connection, or a WebSocket. It tells how much it holds, whenever that changes. The first bytes are not counted: most never hold more, and
/// do nothing in common with the others.
/// </summary>
internal struct HeldShare
{
    /// <summary>What anyone may hold.</summary>
    public const int Own = 16 * 1024;

    /// <summary>
    /// What a connection counts for, with what waits, once its client does not read. The kernel holds what it took of the response, and what the client sends meanwhile: twice this at the most, and seldom that.
    /// It is not ours, but a container pays for it all the same.
    /// </summary>
    public const int OfKernel = 128 * 1024;

    private const int LeastOfKernel = 64 * 1024; // that are lent to it

    /// <summary>
    /// The same while something leaves: of what is lent to the kernel (<see cref="ITakesPieces.ReadsLater"/>), nothing when that is little. It waits for its turn, and not for the client, and a thousand connections may
    /// do so at once.
    /// </summary>
    /// <param name="lent">The bytes that are lent, or 0: what waits has found no room.</param>
    public static int OfKernelWith(long lent) => lent is > 0 and < LeastOfKernel ? 0 : OfKernel;

    private const int Step = 64 * 1024, SmallStep = 16 * 1024;

    private long _counted;

    /// <summary>So many bytes are held from now on, all together. False: there is no room for them, and those of before are still counted.</summary>
    public bool TryHold(long bytes) => (bytes <= Own && _counted == 0) || TryCount(bytes);

    private bool TryCount(long bytes)
    {
        if (bytes <= _counted && bytes > _counted / 2)
            return true;
        int step = bytes < Step ? SmallStep : Step;
        long count = bytes <= Own ? 0 : (bytes + step - 1) / step * step;
        if (count > _counted && !HeldBytes.TryTake(count - _counted))
            return false;
        if (count < _counted)
            HeldBytes.Give(_counted - count);
        _counted = count;
        return true;
    }
}
