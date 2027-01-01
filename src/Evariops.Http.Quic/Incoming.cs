using System.Buffers;

namespace Evariops.Http.Quic;

/// <summary>
/// Bytes that come in any order, some of them twice, and are read in theirs. What is before a hole waits for nobody. How far they may go is for whoever has this to see: it
/// holds memory up to the last that came.
/// </summary>
internal sealed class Incoming
{
    private const int MostHoles = 1000; // more than losses make: each costs the server more than its client

    private byte[] _bytes = [];
    private int _start;                  // where the next to be read is
    private long _end;                   // behind the last that came
    private readonly Ranges _behind = new(); // those that a hole comes before

    /// <summary>How many were read, and up to where there is no hole.</summary>
    public long Read { get; private set; }

    public long Ready { get; private set; }

    /// <summary>It is for other bytes from now on, of which none has come.</summary>
    public void Begin()
    {
        Release();
        Read = Ready = _end = 0;
    }

    /// <summary>Whether it came with many holes, and there is the memory for them still.</summary>
    public bool WasLong { get; private set; }

    /// <summary>What may be read.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(_start, (int)(Ready - Read));

    public void Write(long offset, ReadOnlySpan<byte> bytes)
    {
        long end = offset + bytes.Length;
        if (end <= Ready)
            return; // it came already
        if (offset < Ready)
        {
            bytes = bytes[(int)(Ready - offset)..];
            offset = Ready;
        }

        MakeRoom(end);
        bytes.CopyTo(_bytes.AsSpan(_start + (int)(offset - Read)));
        _end = Math.Max(_end, end);
        if (offset > Ready)
        {
            _behind.Add(offset, end);
            WasLong |= _behind.Count > Ranges.Many;
            if (_behind.Count > MostHoles)
                throw new QuicException(QuicError.Internal, "What comes has more holes than are kept.");
            return;
        }

        Ready = end;
        while (_behind.Count > 0 && _behind[0].Start <= Ready)
        {
            Ready = Math.Max(Ready, _behind[0].End);
            _behind.RemoveBelow(_behind[0].End);
        }
    }

    private void MakeRoom(long end)
    {
        int needed = (int)(end - Read), held = (int)(_end - Read);
        if (_start + needed <= _bytes.Length)
            return;
        byte[] into = needed <= _bytes.Length ? _bytes : ArrayPool<byte>.Shared.Rent(Math.Max(needed, Math.Min(2 * _bytes.Length, 1 << 20)));
        _bytes.AsSpan(_start, held).CopyTo(into);
        if (into != _bytes && _bytes.Length > 0)
            ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = into;
        _start = 0;
    }

    /// <summary>
    /// Takes what may be read, with the array of the pool that it lies in, which is for who takes it to give back. What is behind a hole goes on in another: whichever of the two is shorter is copied, so that a client that
    /// leaves many holes has no more copied than it sends.
    /// </summary>
    public ReadOnlyMemory<byte> Take(out byte[]? array)
    {
        int count = (int)(Ready - Read), behind = (int)(_end - Ready);
        array = null;
        if (count == 0)
            return default;
        if (behind > count)
        {
            array = ArrayPool<byte>.Shared.Rent(count);
            Bytes.CopyTo(array);
            Consume(count);
            return array.AsMemory(0, count);
        }

        array = _bytes;
        ReadOnlyMemory<byte> piece = array.AsMemory(_start, count);
        _bytes = behind == 0 ? [] : ArrayPool<byte>.Shared.Rent(behind);
        array.AsSpan(_start + count, behind).CopyTo(_bytes);
        _start = 0;
        Read += count;
        return piece;
    }

    /// <summary>So many of <see cref="Bytes"/> were read.</summary>
    public void Consume(int count)
    {
        Read += count;
        _start += count;
        if (Read == _end)
            Release();
    }

    /// <summary>Gives its memory back. What was not read is lost.</summary>
    public void Release()
    {
        if (_bytes.Length > 0)
            ArrayPool<byte>.Shared.Return(_bytes);
        _bytes = [];
        _start = 0;
        _behind.Clear();
        Read = Ready = _end;
    }
}
