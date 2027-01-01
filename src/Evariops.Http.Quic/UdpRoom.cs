using System.Buffers;
using System.Runtime.InteropServices;
using Evariops.Http.Buffers;

namespace Evariops.Http.Quic;

/// <summary>
/// Where the datagrams of a connection are written, and which they leave from. Whoever takes one writes there, and gives it to a port (<see cref="UdpPort.Send(UdpRoom, int, UdpPeer, Mark)"/>), which has it from then
/// on, for as long as the kernel may read it, and gives it back. What is there at first is what it held before: nothing leaves but what was written since.
/// </summary>
internal sealed class UdpRoom : IMemoryOwner<byte>
{
    /// <summary>The bytes that leave together at most.</summary>
    public const int Length = UdpPort.MostTogether * QuicLink.LeastDatagram;

    private const int MostKept = 4; // of each processor: most come back at once, but for those that wait for the kernel

    private static readonly Spare<UdpRoom> s_kept = new(static () => new UdpRoom(), MostKept);

    private int _isTaken;

    private UdpRoom() => Memory = MemoryMarshal.CreateFromPinnedArray(GC.AllocateUninitializedArray<byte>(Length, pinned: true), 0, Length);

    /// <summary>All of it, where it stays.</summary>
    public Memory<byte> Memory { get; }

    /// <summary>One that nobody else has.</summary>
    public static UdpRoom Take()
    {
        UdpRoom room = s_kept.Take();
        room._isTaken = 1;
        return room;
    }

    /// <summary>The bytes before a place have left: those behind it take theirs. Gives how many they are.</summary>
    public int KeepFrom(int left, int length)
    {
        Memory.Span[left..length].CopyTo(Memory.Span);
        return length - left;
    }

    /// <summary>Nobody reads it any more, nor writes there. Once for each time that it was taken: it would be of two connections otherwise.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isTaken, 0) != 0)
            s_kept.Give(this);
    }
}
