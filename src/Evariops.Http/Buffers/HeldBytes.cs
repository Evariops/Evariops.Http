namespace Evariops.Http.Buffers;

/// <summary>
/// What all the connections together hold of messages that are not whole. Each is bounded, but there is no bound to how many connections send one:
/// past an eighth of the memory that the process may use, no more is held.
/// </summary>
internal static class HeldBytes
{
    private static readonly long s_most = Math.Max(16 << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8);
    private static long s_held;

    public static bool TryTake(int count)
    {
        if (Interlocked.Add(ref s_held, count) <= s_most)
            return true;
        Give(count);
        return false;
    }

    public static void Give(int count) => Interlocked.Add(ref s_held, -count);
}
