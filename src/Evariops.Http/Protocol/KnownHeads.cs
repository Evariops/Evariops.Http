using System.Buffers.Binary;
using System.Numerics;

namespace Evariops.Http.Protocol;

/// <summary>
/// The heads that a client sends again and again, over HTTP/2 or HTTP/3, as one does that asks for the same few things: as they were read, and found to be those of requests. The same bytes say the same for as long as the table
/// of the connection has not changed, and what they have said is taken as it is. Each connection has its own: nothing of a client is ever taken for another's.
/// </summary>
internal sealed class KnownHeads
{
    private const int PlaceBits = 4, Places = 1 << PlaceBits;
    private const int LeastBlock = 4, MostBlock = 256;
    private const int MostOfAll = 8 * 1024;   // bytes, for a connection

    private struct Place
    {
        public ulong Seen;       // what was here last: a head is kept once it comes again, for most never do
        public byte[]? Block;    // as it came, in the first bytes: what was here before it had room for more, perhaps
        public int Length;       // 0: there is none
        public uint Version;     // of the table
        public bool Ends;
        public Head? Head;
        public StreamExchange.Said Said;

        /// <summary>Another is here from now on, in the same memory where it has room for it.</summary>
        public void Take(ReadOnlySpan<byte> block, Head head)
        {
            if (Block!.Length < block.Length)
                Block = new byte[block.Length];
            block.CopyTo(Block);
            Head!.CopyFrom(head);
        }

        public readonly int Size => Block is null ? 0 : Block.Length + Head!.Size;
    }

    private Place[]? _places;
    private int _size;

    /// <summary>Has a request be that of a head which came before. False: this one has to be read.</summary>
    /// <param name="block">The head, as it came.</param>
    /// <param name="ends">Whether the request has no body.</param>
    /// <param name="version">That of the table, where there is one: each change of it makes another.</param>
    /// <param name="request">The request, that has begun.</param>
    public bool TryTell(ReadOnlySpan<byte> block, bool ends, uint version, StreamExchange request)
    {
        if (_places is null || block.Length is < LeastBlock or > MostBlock)
            return false;
        ref Place place = ref _places[PlaceOf(Mix(block))];
        if (place.Length == 0 || place.Version != version || place.Ends != ends || !block.SequenceEqual(place.Block.AsSpan(0, place.Length)))
            return false;
        ((IFieldSink)request).Head.CopyFrom(place.Head!);
        request.Hear(place.Said);
        return true;
    }

    /// <summary>A head was read, that is one of a request, and has left the table as it was. It is kept if it has come before.</summary>
    public void Read(ReadOnlySpan<byte> block, bool ends, uint version, StreamExchange request)
    {
        if (block.Length is < LeastBlock or > MostBlock)
            return;
        ulong mixed = Mix(block);
        ref Place place = ref (_places ??= new Place[Places])[PlaceOf(mixed)];
        if (place.Seen != mixed)
        {
            place.Seen = mixed;
            return;
        }

        Head head = ((IFieldSink)request).Head;
        place.Length = 0;
        if (!request.TryTell(out place.Said) || !head.IsPlain)
            return;
        _size -= place.Size;
        if (place.Block is null || _size + place.Size + block.Length + head.UsedSize > MostOfAll) // it may have to grow, which takes no more than that
            (place.Block, place.Head) = (null, null);
        if (_size + block.Length + head.UsedSize > MostOfAll)
            return;
        if (place.Block is null)
            (place.Block, place.Head) = (block.ToArray(), head.Copy());
        else
            place.Take(block, head);
        (place.Length, place.Version, place.Ends) = (block.Length, version, ends);
        _size += place.Size;
    }

    private static ulong Mix(ReadOnlySpan<byte> block)
    {
        ulong first, last;
        if (block.Length >= sizeof(ulong))
            (first, last) = (BinaryPrimitives.ReadUInt64LittleEndian(block), BinaryPrimitives.ReadUInt64LittleEndian(block[^sizeof(ulong)..]));
        else
            (first, last) = (BinaryPrimitives.ReadUInt32LittleEndian(block), BinaryPrimitives.ReadUInt32LittleEndian(block[^sizeof(uint)..]));
        return (first + (uint)block.Length ^ BitOperations.RotateLeft(last, 29)) * 0x9E3779B97F4A7C15;
    }

    private static int PlaceOf(ulong mixed) => (int)(mixed >> (64 - PlaceBits));
}
