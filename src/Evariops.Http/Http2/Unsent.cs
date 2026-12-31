using System.Buffers;

namespace Evariops.Http.Http2;

/// <summary>
/// What a stream has written and not sent: copies, in arrays of the pool, and memory of others that stays as it is. It leaves from where it lies: an array that something was shown of is the connection's to give back
/// (<see cref="Outbox"/>), once that has left.
/// </summary>
internal sealed class Unsent
{
    private const int LeastArray = 4 * 1024, MostArray = 64 * 1024; // for bytes that come little by little

    private struct Piece
    {
        public byte[]? Array;               // of the pool, or null...
        public ReadOnlyMemory<byte> Theirs; // ... then it is somebody else's
        public int Start, End;
        public bool IsShown;                // some of it is in what leaves, or is to leave

        public readonly int Length => End - Start;
    }

    private Piece[] _pieces = [];
    private int _first, _count;

    /// <summary>The bytes that wait.</summary>
    public long Length { get; private set; }

    /// <summary>Those of them that were copied.</summary>
    public long Held { get; private set; }

    private ref Piece First => ref _pieces[_first];
    private ref Piece Last => ref _pieces[_first + _count - 1];

    private void Add(in Piece piece)
    {
        if (_first + _count == _pieces.Length)
        {
            Piece[] into = _count <= _pieces.Length / 2 && _count > 0 ? _pieces : new Piece[Math.Max(2, 2 * _count)];
            Array.Copy(_pieces, _first, into, 0, _count);
            if (into == _pieces)
                Array.Clear(into, _count, into.Length - _count);
            (_pieces, _first) = (into, 0);
        }

        _pieces[_first + _count++] = piece;
    }

    /// <summary>Adds a copy.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        Length += bytes.Length;
        Held += bytes.Length;
        while (!bytes.IsEmpty)
        {
            int had = _count > 0 ? Last.Array?.Length ?? 0 : 0;
            if (had == 0 || Last.End == had)
                Add(new Piece { Array = ArrayPool<byte>.Shared.Rent(Math.Max(bytes.Length, Math.Clamp(2 * had, LeastArray, MostArray))) });
            ref Piece last = ref Last;
            int count = Math.Min(bytes.Length, last.Array!.Length - last.End);
            bytes[..count].CopyTo(last.Array.AsSpan(last.End));
            last.End += count;
            bytes = bytes[count..];
        }
    }

    public void Write(in ReadOnlySequence<byte> bytes)
    {
        foreach (ReadOnlyMemory<byte> piece in bytes)
            Write(piece.Span);
    }

    /// <summary>Adds bytes from where they are, which nobody ever changes.</summary>
    public void Show(ReadOnlyMemory<byte> bytes)
    {
        Length += bytes.Length;
        Add(new Piece { Theirs = bytes, End = bytes.Length });
    }

    /// <summary>The next to leave, <paramref name="most"/> bytes at most, and whether they are a copy. There is something.</summary>
    public ReadOnlyMemory<byte> Next(int most, out bool isHeld)
    {
        ref Piece first = ref First;
        isHeld = first.Array is not null;
        return (first.Array ?? first.Theirs).Slice(first.Start, Math.Min(most, first.Length));
    }

    /// <summary>So many bytes were written to what leaves; or are shown there, and leave from here.</summary>
    public void Sent(int count, bool isShown, Outbox leaving)
    {
        if (count == 0)
            return;
        ref Piece first = ref First;
        first.Start += count;
        first.IsShown |= isShown;
        Length -= count;
        if (first.Array is not null)
            Held -= count;
        if (first.Length == 0)
            Drop(leaving);
    }

    private void Drop(Outbox leaving)
    {
        ref Piece first = ref First;
        if (first.Array is { } array)
        {
            if (first.IsShown)
                leaving.Keep(array, first.Length);
            else
                ArrayPool<byte>.Shared.Return(array);
        }

        first = default;
        _first = --_count == 0 ? 0 : _first + 1;
    }

    /// <summary>None of it will be sent. Gives how many bytes are held no more: those of an array that something was shown of are, until that has left.</summary>
    public long GiveUp(Outbox leaving)
    {
        long given = 0;
        while (_count > 0)
        {
            if (First.Array is not null && !First.IsShown)
                given += First.Length;
            Drop(leaving);
        }

        Length = Held = 0;
        return given;
    }
}
