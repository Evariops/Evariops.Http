using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;

namespace Evariops.Http.Hosting;

/// <summary>
/// How many connections each address has, and no more than it may. Of IPv6 the first half of an address counts: whoever has one has all of those that share it, and would come from another each time.
/// </summary>
internal sealed class ClientCounts(int most)
{
    private readonly ConcurrentDictionary<ulong, int> _counts = new();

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
        while (true)
        {
            if (!_counts.TryGetValue(key, out int count))
            {
                if (_counts.TryAdd(key, 1))
                    return true;
            }
            else if (count >= most)
            {
                return false;
            }
            else if (_counts.TryUpdate(key, count + 1, count))
            {
                return true;
            }
        }
    }

    /// <summary>One less. An address that has none left is forgotten.</summary>
    public void Remove(ulong key)
    {
        while (_counts.TryGetValue(key, out int count))
        {
            if (count > 1 ? _counts.TryUpdate(key, count - 1, count) : _counts.TryRemove(new KeyValuePair<ulong, int>(key, count)))
                return;
        }
    }
}
