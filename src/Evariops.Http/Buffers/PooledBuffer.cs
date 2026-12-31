using System.Buffers;

namespace Evariops.Http.Buffers;

/// <summary>Bytes that grow in memory rented from the pool, and go back to it once cleared: one that is empty holds nothing.</summary>
internal sealed class PooledBuffer : IBufferWriter<byte>
{
    private byte[] _bytes = [];
    private int _start, _end;

    public int Length => _end - _start;

    /// <summary>What it takes, whatever is written there.</summary>
    public int Capacity => _bytes.Length;

    /// <summary>What may be written before it takes more.</summary>
    public int Free => _bytes.Length - _end;

    public ReadOnlySpan<byte> Written => _bytes.AsSpan(_start, _end - _start);
    public ReadOnlyMemory<byte> WrittenMemory => _bytes.AsMemory(_start, _end - _start);
    public Span<byte> WrittenSpan => _bytes.AsSpan(_start, _end - _start);

    /// <summary>What was written and one byte more, if there is room for it.</summary>
    public Span<byte> WrittenAndMore => _bytes.AsSpan(_start, Math.Min(_end + 1, _bytes.Length) - _start);

    public Span<byte> GetSpan(int size = 0)
    {
        if (_bytes.Length - _end < Math.Max(size, 1))
            Grow(Math.Max(size, 1));
        return _bytes.AsSpan(_end);
    }

    public Memory<byte> GetMemory(int size = 0)
    {
        if (_bytes.Length - _end < Math.Max(size, 1))
            Grow(Math.Max(size, 1));
        return _bytes.AsMemory(_end);
    }

    public void Advance(int count) => _end += count;

    public void Write(ReadOnlySpan<byte> data)
    {
        data.CopyTo(GetSpan(data.Length));
        _end += data.Length;
    }

    public void Write(in ReadOnlySequence<byte> data)
    {
        foreach (ReadOnlyMemory<byte> piece in data)
            Write(piece.Span);
    }

    /// <summary>The first bytes were used.</summary>
    public void Consume(int count)
    {
        _start += count;
        if (_start == _end)
            Release();
    }

    /// <summary>The last bytes are not wanted.</summary>
    public void Shorten(int count) => _end -= count;

    public void Clear() => _start = _end = 0;

    /// <summary>Gives away the array that all of it lies in: nothing is here any more.</summary>
    public ReadOnlyMemory<byte> Take(out byte[] array)
    {
        ReadOnlyMemory<byte> written = WrittenMemory;
        (array, _bytes, _start, _end) = (_bytes, [], 0, 0);
        return written;
    }

    public void Release()
    {
        _start = _end = 0;
        if (_bytes.Length == 0)
            return;
        ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = [];
    }

    private void Grow(int size)
    {
        int length = Length;
        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(checked(length + size), Math.Min(Math.Max(4096, length * 2), 1 << 30)));
        _bytes.AsSpan(_start, length).CopyTo(larger);
        if (_bytes.Length > 0)
            ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = larger;
        _start = 0;
        _end = length;
    }
}
