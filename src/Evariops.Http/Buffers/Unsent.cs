using System.Buffers;

namespace Evariops.Http.Buffers;

/// <summary>Who gives arrays back to the pool, once what lies in them has left.</summary>
internal interface IKeepsArrays
{
    /// <summary>Nobody else needs this one. So many bytes of it will never leave.</summary>
    void Keep(byte[] array, int rest);
}

/// <summary>
/// What was written and not sent: in arrays of the pool, and in memory of others that stays as it is. It leaves from where it lies. An array goes with it, or stays here until all of it was shown.
/// </summary>
internal sealed class Unsent : IBufferWriter<byte>
{
    /// <summary>From so many bytes on, a body stays where it is. Fewer are copied behind what is there: that costs less than one piece more.</summary>
    public const int WorthShowing = 4 * 1024;

    private const int LeastArray = 4 * 1024, MostArray = 64 * 1024; // for bytes that come little by little

    private struct Piece
    {
        public ReadOnlyMemory<byte> Bytes; // never none
        public byte[]? Array; // of the pool, that they lie in; or null: they stay as they are
        public bool IsShown;  // some of it is in what leaves, or is to leave
    }

    private Piece[] _pieces = [];
    private int _first, _count;

    // Behind them: the array that is written to, up to there. It becomes a piece once that is over
    private byte[]? _open;
    private int _end;

    /// <summary>The bytes that wait.</summary>
    public long Length { get; private set; }

    /// <summary>Those of them that are in memory of the server.</summary>
    public long Held { get; private set; }

    /// <summary>Whether they lie in one piece, or there are none.</summary>
    public bool IsOne => _count + (_end > 0 ? 1 : 0) <= 1;

    /// <summary>All of them, when they lie in one piece.</summary>
    public ReadOnlySpan<byte> Whole => _count == 0 ? _open.AsSpan(0, _end) : First.Bytes.Span;

    private ref Piece First => ref _pieces[_first];

    // ---- Written --------------------------------------------------------------------------------------------

    /// <summary>For bytes that are written here, behind what is there.</summary>
    public Span<byte> GetSpan(int size = 0) => Room(size).AsSpan(_end);

    public Memory<byte> GetMemory(int size = 0) => Room(size).AsMemory(_end);

    private byte[] Room(int size) => _open is { } open && open.Length - _end >= Math.Max(size, 1) ? open : Open(size);

    private byte[] Open(int size)
    {
        int had = _open?.Length ?? 0;
        Close();
        return _open = ArrayPool<byte>.Shared.Rent(Math.Max(size, Math.Clamp(2 * had, LeastArray, MostArray)));
    }

    /// <summary>Nothing more is written to the array.</summary>
    private void Close()
    {
        if (_open is not { } array)
            return;
        if (_end > 0)
            Add(array.AsMemory(0, _end), array);
        else
            ArrayPool<byte>.Shared.Return(array);
        (_open, _end) = (null, 0);
    }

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

    public void Advance(int count)
    {
        _end += count;
        Length += count;
        Held += count;
    }

    /// <summary>Adds a copy.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            Span<byte> room = GetSpan(_open is null || _open.Length == _end ? bytes.Length : 1);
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

        Close();
        Add(bytes, array);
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

    // ---- Sent -----------------------------------------------------------------------------------------------

    /// <summary>The next to leave, <paramref name="most"/> bytes at most, and whether they are in memory of the server. There is something.</summary>
    public ReadOnlyMemory<byte> Next(int most, out bool isHeld)
    {
        if (_count == 0)
            Close();
        ref Piece first = ref First;
        isHeld = first.Array is not null;
        return first.Bytes[..Math.Min(most, first.Bytes.Length)];
    }

    /// <summary>So many bytes were copied to what leaves; or are shown there, and leave from here.</summary>
    public void Sent(int count, bool isShown, IKeepsArrays leaving)
    {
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
        if (_count == 0)
            Close();
        ref Piece first = ref First;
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

    /// <summary>Gives all of it to another, behind what that has.</summary>
    public void MoveTo(Unsent other)
    {
        Close();
        other.Close();
        for (; _count > 0; Remove())
            other.Add(First.Bytes, First.Array);
        other.Length += Length;
        other.Held += Held;
        Length = Held = 0;
    }

    /// <summary>All the pieces, one behind the other, in an array that is as large as that takes. They are still here.</summary>
    public ReadOnlySpan<ReadOnlyMemory<byte>> ShowAll(ref ReadOnlyMemory<byte>[] into)
    {
        Close();
        if (into.Length < _count)
            into = new ReadOnlyMemory<byte>[Math.Max(_count, 8)];
        for (int i = 0; i < _count; i++)
            into[i] = _pieces[_first + i].Bytes;
        return into.AsSpan(0, _count);
    }

    /// <summary>A copy of all the bytes in one array of the pool, that is for who asks to give back.</summary>
    public byte[] Join()
    {
        Close();
        byte[] whole = ArrayPool<byte>.Shared.Rent(checked((int)Length));
        int at = 0;
        for (int i = _first; i < _first + _count; i++)
        {
            _pieces[i].Bytes.Span.CopyTo(whole.AsSpan(at));
            at += _pieces[i].Bytes.Length;
        }

        return whole;
    }

    // ---- Forgotten ------------------------------------------------------------------------------------------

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

    /// <summary>All of it was read, by whoever has it alone: it is empty again. What was small enough keeps its array, for the next.</summary>
    public void Clear()
    {
        if (_count == 0 && _open is { Length: LeastArray })
            Length = Held = _end = 0;
        else
            GiveUp();
    }

    /// <summary>None of it will be sent. Gives how many bytes are held no more: those of an array that something was shown of are, until that has left.</summary>
    public long GiveUp(IKeepsArrays? leaving = null)
    {
        long given = _end;
        GiveBack(_open);
        for (; _count > 0; Drop(leaving))
        {
            if (First.Array is not null && !First.IsShown)
                given += First.Bytes.Length;
        }

        (_open, _end, Length, Held) = (null, 0, 0, 0);
        return given;
    }
}
