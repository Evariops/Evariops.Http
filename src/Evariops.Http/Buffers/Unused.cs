namespace Evariops.Http.Buffers;

/// <summary>Gives the collector what waits to serve again, when it says that it is worth it: at a full collection, if the last was some time ago. A server that is busy has it back by the next request.</summary>
internal static class Unused
{
    private const int Apart = 10_000; // milliseconds: a server that makes the collector work all the time would not keep anything otherwise

    private static Action[] s_told = [];
    private static long s_at = Environment.TickCount64;

    static Unused() => _ = new AtFullCollections();

    /// <summary>To be called then, on a thread of the collector's: for what lasts as long as the process.</summary>
    public static void Tell(Action gives)
    {
        Action[] told;
        do
            told = Volatile.Read(ref s_told);
        while (Interlocked.CompareExchange(ref s_told, [.. told, gives], told) != told);
    }

    /// <summary>All of it goes.</summary>
    public static void Give()
    {
        foreach (Action gives in Volatile.Read(ref s_told))
            gives();
    }

    /// <summary>An object that nothing has: its finalizer runs after a collection, and a full one once it is old.</summary>
    private sealed class AtFullCollections
    {
        ~AtFullCollections()
        {
            if (Environment.HasShutdownStarted)
                return;
            long now = Environment.TickCount64;
            if (now - s_at >= Apart)
            {
                s_at = now;
                Give();
            }

            GC.ReRegisterForFinalize(this);
        }
    }
}
