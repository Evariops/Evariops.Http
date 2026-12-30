using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Evariops.Http.Routing;

/// <summary>What has a name in the routes, by it. The names are those of the application, and never a client's: how they are spread needs no secret.</summary>
/// <remarks>Whoever looks for one takes no lock: nothing is added once requests are served.</remarks>
internal sealed class NameTable<T> where T : class
{
    private struct Place
    {
        public byte[]? Name;
        public T? Value;
        public uint Hash;
    }

    private Place[] _places = new Place[4]; // a power of two, no more than half of them taken: there is always a free one, where a search ends
    private int _count;
    private ulong _lengths; // of the names, a bit for each: most of what is not there has another

    public T? Find(ReadOnlySpan<byte> name)
    {
        if ((_lengths >> name.Length & 1) == 0) // those that are 64 apart share theirs
            return null;
        Place[] places = _places;
        uint hash = HashOf(name);
        for (uint at = hash; ; at++)
        {
            ref Place place = ref places[at & (uint)(places.Length - 1)];
            if (place.Name is not { } its)
                return null;
            if (place.Hash == hash && name.SequenceEqual(its))
                return place.Value;
        }
    }

    /// <summary>One more, whose name is not there.</summary>
    public void Add(byte[] name, T value)
    {
        _lengths |= 1UL << name.Length;
        if (++_count * 2 > _places.Length)
        {
            Place[] before = _places;
            _places = new Place[before.Length * 2];
            foreach (Place place in before)
            {
                if (place.Name is not null)
                    Put(place);
            }
        }

        Put(new Place { Name = name, Value = value, Hash = HashOf(name) });
    }

    private void Put(Place one)
    {
        uint at = one.Hash;
        while (_places[at & (uint)(_places.Length - 1)].Name is not null)
            at++;
        _places[at & (uint)(_places.Length - 1)] = one;
    }

    /// <summary>Of the length, and of the bytes at both ends and in the middle: names of one application that share them all are few.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HashOf(ReadOnlySpan<byte> name)
    {
        ulong first = 0, last = 0;
        if (name.Length >= 8)
        {
            first = BinaryPrimitives.ReadUInt64LittleEndian(name);
            last = BinaryPrimitives.ReadUInt64LittleEndian(name[^8..]);
            if (name.Length > 16)
                last ^= BitOperations.RotateLeft(BinaryPrimitives.ReadUInt64LittleEndian(name[(name.Length / 2 - 4)..]), 21);
        }
        else if (name.Length >= 4)
        {
            first = BinaryPrimitives.ReadUInt32LittleEndian(name);
            last = BinaryPrimitives.ReadUInt32LittleEndian(name[^4..]);
        }
        else if (name.Length > 0)
        {
            first = name[0] | (uint)name[name.Length / 2] << 8 | (uint)name[^1] << 16;
        }

        ulong mixed = (first + (uint)name.Length) * 0x9E3779B97F4A7C15;
        return (uint)(((mixed ^ mixed >> 32 ^ last) * 0xC2B2AE3D27D4EB4F) >> 32);
    }
}
