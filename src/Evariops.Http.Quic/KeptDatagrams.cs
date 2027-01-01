using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Evariops.Http.Quic;

/// <summary>
/// What came at a port by one call of the system, of which some could not be read at once, for somebody else had to do with the connection: it stays where it came, until the last of those who read it has. Nobody copies it.
/// </summary>
/// <param name="memory">All of it. Another has it from the moment that it is disposed of.</param>
/// <param name="isRead">Called then.</param>
internal sealed class KeptDatagrams(IMemoryOwner<byte> memory, Action isRead)
{
    private int _readers = 1; // the port, for as long as it gives them

    /// <summary>One of them, for somebody who is to <see cref="Release"/> it. From the thread that gives them, while it does.</summary>
    public Memory<byte> Take(Span<byte> datagram)
    {
        Memory<byte> all = memory.Memory;
        nint at = Unsafe.ByteOffset(ref MemoryMarshal.GetReference(all.Span), ref MemoryMarshal.GetReference(datagram));
        Memory<byte> there = all.Slice(checked((int)at), datagram.Length); // it is among them, or this fails
        Interlocked.Increment(ref _readers);
        return there;
    }

    /// <summary>Any thread, once for each that has one.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _readers) != 0)
            return;
        memory.Dispose();
        isRead();
    }
}
