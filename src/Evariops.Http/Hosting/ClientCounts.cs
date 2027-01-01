using System.Buffers.Binary;
using System.Net;

namespace Evariops.Http.Hosting;

/// <summary>
/// How many connections each address has, and no more than it may. Of IPv6 the first half of an address counts: whoever has one has all of those that share it, and would come from another each time.
/// </summary>
internal sealed class ClientCounts(int most)
{
    private const int Forgotten = -1;

    /// <summary>The connections of one address. Once it has none, this is over: whoever has just found it looks for another.</summary>
    private sealed class Counter
    {
        public int Count = 1;
    }

    private readonly KeyTable<Counter> _counts = new();

    /// <summary>The addresses that have a connection.</summary>
    public int Count => _counts.Count;

    /// <summary>Whose it is, for these counts.</summary>
    public static ulong KeyOf(IPAddress address)
    {
        const ulong OfIpV4 = 0xFFFF_0000_0000; // no address of IPv6 begins so
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int length);
        if (length == 4)
            return OfIpV4 | BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (address.IsIPv4MappedToIPv6)
            return OfIpV4 | BinaryPrimitives.ReadUInt32BigEndian(bytes[12..]);
        return BinaryPrimitives.ReadUInt64BigEndian(address.IsIPv6LinkLocal ? bytes[8..] : bytes); // on a link, the first half is the same for all
    }

    /// <summary>One more, unless it has as many as it may.</summary>
    public bool TryAdd(ulong key)
    {
        Counter? own = null;
        while (true)
        {
            Counter counter = _counts.Find(key) ?? _counts.GetOrAdd(key, own ??= new Counter());
            if (counter == own)
                return true; // it has the first one
            int count = Volatile.Read(ref counter.Count);
            if (count == Forgotten)
                _counts.Remove(key, counter); // by who has found it so, and does not wait for the one that is about to
            else if (count >= most)
                return false;
            else if (Interlocked.CompareExchange(ref counter.Count, count + 1, count) == count)
                return true;
        }
    }

    /// <summary>One less, of those that it has. An address that has none left is forgotten.</summary>
    public void Remove(ulong key)
    {
        Counter counter = _counts.Find(key)!;
        if (Interlocked.Decrement(ref counter.Count) == 0 && Interlocked.CompareExchange(ref counter.Count, Forgotten, 0) == 0)
            _counts.Remove(key, counter);
    }
}
