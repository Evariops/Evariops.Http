using System.Buffers;

namespace Evariops.Http.Buffers;

/// <summary>Who gives arrays back to the pool, once what lies in them has left.</summary>
internal interface IKeepsArrays
{
    /// <summary>Nobody else needs this one. So many bytes of it will never leave.</summary>
    void Keep(byte[] array, int rest);
}

/// <summary>
/// What a stream has written and not sent: arrays of the pool, and memory of others that stays as it is. It leaves from where it lies. An array goes with it, or stays here until all of it was shown.
/// </summary>
internal sealed class Unsent
{
    /// <summary>From so many bytes on, a body stays where it is. Fewer are copied behind what is there: that costs less than one piece more.</summary>
    public const int WorthShowing = 4 * 1024;

    private const int LeastArray = 4 * 1024, MostArray = 64 * 1024; // for bytes that come little by little

    private struct Piece
    {
        public ReadOnlyMemory<byte> Bytes;
        public byte[]? Array; // of the pool, that they lie in; or null: they stay as they are
        public bool IsShown;  // some of it is in what leaves, or is to leave
    }

    private Piece[] _pieces = [];
    private int _first, _count;
    private int _end; // of what is written in the last array, or its length: no more is

    /// <summary>The bytes that wait.</summary>
    public long Length { get; private set; }

    /// <summary>Those of them that are in memory of the server.</summary>
    public long Held { get; private set; }

    private ref Piece First => ref _pieces[_first];
    private ref Piece Last => ref _pieces[_first + _count - 1];

    private void Add(ReadOnlyMemory<byte> bytes, byte[]? array)
    {
        if (_first + _count == _pieces.Length)
        {
            Piece[] into = _count <= _pieces.Length / 2 && _count > 0 ? _pieces : new Piece[Math.Max(2, 2 * _count)];
            Array.Copy(_pieces, _first, into, 0, _count);
            if (into == _pieces)
                Array.Clear(into, _count, into.Length - _count);
            (_pieces, _first) = (into, 0);
        }

        _pieces[_first + _count++] = new Piece { Bytes = bytes, Array = array };
    }

    /// <summary>For bytes that are written here, behind what is there.</summary>
    public Span<byte> GetSpan(int size)
    {
        byte[]? last = _count > 0 ? Last.Array : null;
        if (last is null || last.Length - _end < Math.Max(size, 1))
        {
            int had = last?.Length ?? 0;
            last = ArrayPool<byte>.Shared.Rent(Math.Max(size, Math.Clamp(2 * had, LeastArray, MostArray)));
            Add(default, last);
            _end = 0;
        }

        return last.AsSpan(_end);
    }

    public void Advance(int count)
    {
        ref Piece last = ref Last;
        last.Bytes = last.Array.AsMemory(_end - last.Bytes.Length, last.Bytes.Length + count); // it begins where what left of it ended
        _end += count;
        Length += count;
        Held += count;
    }

    /// <summary>Adds a copy.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            bool isFull = _count == 0 || Last.Array is not { } last || last.Length == _end;
            Span<byte> room = GetSpan(isFull ? bytes.Length : 1);
            int count = Math.Min(bytes.Length, room.Length);
            bytes[..count].CopyTo(room);
            Advance(count);
            bytes = bytes[count..];
        }
    }

    public void Write(in ReadOnlySequence<byte> bytes)
    {
        foreach (ReadOnlyMemory<byte> piece in bytes)
            Write(piece.Span);
    }

    /// <summary>Adds bytes from where they are, which nobody changes any more. With an array, that is of the pool and that they lie in: it is this one's to give back.</summary>
    public void Show(ReadOnlyMemory<byte> bytes, byte[]? array)
    {
        if (bytes.Length < WorthShowing)
        {
            Write(bytes.Span);
            GiveBack(array);
            return;
        }

        Add(bytes, array);
        _end = array?.Length ?? 0;
        Length += bytes.Length;
        if (array is not null)
            Held += bytes.Length;
    }

    /// <summary>Gives an array back to the pool, if there is one.</summary>
    public static void GiveBack(byte[]? array)
    {
        if (array is { Length: > 0 })
            ArrayPool<byte>.Shared.Return(array);
    }

    /// <summary>The next to leave, <paramref name="most"/> bytes at most, and whether they are in memory of the server. There is something.</summary>
    public ReadOnlyMemory<byte> Next(int most, out bool isHeld)
    {
        ref Piece first = ref Begin();
        isHeld = first.Array is not null;
        return first.Bytes[..Math.Min(most, first.Bytes.Length)];
    }

    /// <summary>So many bytes were copied to what leaves; or are shown there, and leave from here.</summary>
    public void Sent(int count, bool isShown, IKeepsArrays leaving)
    {
        if (count == 0)
            return;
        ref Piece first = ref First;
        first.Bytes = first.Bytes[count..];
        first.IsShown |= isShown;
        Length -= count;
        if (first.Array is not null)
            Held -= count;
        if (first.Bytes.IsEmpty)
            Drop(leaving);
    }

    /// <summary>Takes the next to leave, and the array that it lies in: that is for who takes it to give back. Of what lies in none, <paramref name="most"/> bytes at most. There is something.</summary>
    public ReadOnlyMemory<byte> Take(int most, out byte[]? array)
    {
        ref Piece first = ref Begin();
        array = first.Array;
        ReadOnlyMemory<byte> next = array is null ? first.Bytes[..Math.Min(most, first.Bytes.Length)] : first.Bytes;
        Length -= next.Length;
        if (array is not null)
            Held -= next.Length;
        first.Bytes = first.Bytes[next.Length..];
        if (first.Bytes.IsEmpty)
            Remove();
        return next;
    }

    /// <summary>The first piece that has something.</summary>
    private ref Piece Begin()
    {
        while (First.Bytes.IsEmpty)
            Drop(null); // nothing was written there in the end
        return ref First;
    }

    private void Drop(IKeepsArrays? leaving)
    {
        ref Piece first = ref First;
        if (first.Array is { } array)
        {
            if (first.IsShown)
                leaving!.Keep(array, first.Bytes.Length);
            else
                ArrayPool<byte>.Shared.Return(array);
        }

        Remove();
    }

    private void Remove()
    {
        First = default;
        _first = --_count == 0 ? 0 : _first + 1;
    }

    /// <summary>None of it will be sent. Gives how many bytes are held no more: those of an array that something was shown of are, until that has left.</summary>
    public long GiveUp(IKeepsArrays? leaving = null)
    {
        long given = 0;
        while (_count > 0)
        {
            if (First.Array is not null && !First.IsShown)
                given += First.Bytes.Length;
            Drop(leaving);
        }

        Length = Held = 0;
        return given;
    }
}
