using System.Buffers;
using System.Numerics;

namespace Evariops.Http.Buffers;

/// <summary>
/// The arrays of bytes that serve again, for all of the server. Each ring has some of its own, and so has each processor for the other threads (<see cref="Stock{T}"/>): what .NET shares takes a lock as soon as two arrays of a
/// size are out at once, and a ring has hundreds. Their lengths are powers of 2, and what is in them is what was there before.
/// </summary>
internal sealed class Arrays : ArrayPool<byte>
{
    private const int LeastBits = 4, MostBits = 24; // of the lengths: 16 bytes, 16 MiB. One that is larger is made each time
    private const int LargeBits = 17;               // from there on, .NET keeps them apart, and they are collected with all the rest or not at all: nobody has some of his own

    private const int MostPerCrate = 64, MostBytesPerCrate = 64 * 1024;

    public static new readonly Arrays Shared = new();

    private readonly Shelf<Crates<byte[]>.Place[]>[] _crates = [.. Enumerable.Range(LeastBits, LargeBits - LeastBits).Select(static _ => new Shelf<Crates<byte[]>.Place[]>(Math.Min(2 * Environment.ProcessorCount, 32)))];
    private readonly Shelf<byte[]>[] _large = [.. Enumerable.Range(LargeBits, MostBits - LargeBits + 1).Select(static bits => new Shelf<byte[]>(Math.Clamp(1 << (MostBits - bits), 2, 32)))];
    private readonly Stock<Kept> _stock;

    private Arrays() => _stock = new Stock<Kept>(() => new Kept(_crates), () =>
    {
        foreach (Shelf<Crates<byte[]>.Place[]> shelf in _crates)
            shelf.Clear();
        foreach (Shelf<byte[]> shelf in _large)
            shelf.Clear();
    });

    /// <summary>Those of each length, for one thread at a time.</summary>
    private sealed class Kept(Shelf<Crates<byte[]>.Place[]>[] shelves)
    {
        private readonly Crates<byte[]>?[] _all = new Crates<byte[]>?[shelves.Length];

        public Crates<byte[]> Of(int bits) => _all[bits - LeastBits] ??= new Crates<byte[]>(Math.Clamp(MostBytesPerCrate >> bits, 1, MostPerCrate), shelves[bits - LeastBits]);
    }

    /// <summary>One of <paramref name="minimumLength"/> bytes at least, that is the caller's until it is given back. Whatever is in it, is of somebody else.</summary>
    public override byte[] Rent(int minimumLength)
    {
        if (minimumLength <= 0)
            return minimumLength == 0 ? [] : throw new ArgumentOutOfRangeException(nameof(minimumLength));
        int bits = Math.Max(32 - BitOperations.LeadingZeroCount((uint)minimumLength - 1), LeastBits);
        if (bits > MostBits)
            return GC.AllocateUninitializedArray<byte>(minimumLength);
        byte[]? array;
        if (bits >= LargeBits)
        {
            array = _large[bits - LargeBits].Take();
        }
        else if (_stock.OfRing is { } own)
        {
            array = own.Of(bits).Take();
        }
        else
        {
            Kept kept = _stock.Take();
            array = kept.Of(bits).Take();
            _stock.PutBack(kept);
        }

        return array ?? GC.AllocateUninitializedArray<byte>(1 << bits);
    }

    /// <summary>Nobody reads it any more, nor writes there. Once for each time that it was rented: it would be of two otherwise.</summary>
    public override void Return(byte[] array, bool clearArray = false)
    {
        if (clearArray)
            Array.Clear(array);
        int bits = BitOperations.Log2((uint)array.Length);
        if (bits is < LeastBits or > MostBits || array.Length != 1 << bits)
            return; // it is none of these
        if (bits >= LargeBits)
        {
            _large[bits - LargeBits].TryPut(array);
            return;
        }

        if (_stock.OfRing is { } own)
        {
            own.Of(bits).Give(array);
            return;
        }

        Kept kept = _stock.Take();
        kept.Of(bits).Give(array);
        _stock.PutBack(kept);
    }
}
