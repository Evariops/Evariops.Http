using System.Buffers.Binary;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http2;

/// <summary>
/// The headers of a connection's responses. Its table holds the date and the types of what is served, told once, then named by one byte; the
/// client's decoder does the same as this counts.
/// </summary>
internal sealed class HpackEncoder
{
    private const int TableSize = 4096, Overhead = 32, MostTypes = 8;
    private const int ContentLength = 28, ContentType = 31, Date = 33, StaticEntries = 61;

    private struct Known
    {
        public byte[] Value;
        public int Number;

        // What most responses of this type begin with, as it was written last: that they went well, the date and the type, by their numbers in the table. It is the same until a second has passed, or the table has changed
        public ulong Start;
        public int StartLength, StartAdded;
        public long StartDate;
    }

    private readonly int[] _sizes = new int[TableSize / Overhead]; // of the entries in the table, by number
    private int _added, _oldest, _size;                            // entries are numbered from 0 as they are added
    private long _dateOf = -1;
    private int _date;
    private readonly Known[] _types = new Known[MostTypes];
    private int _typeCount;
    private bool _isOff, _tellsSize;

    /// <summary>The client's table is smaller than usual: nothing is put into it.</summary>
    public void SetClientTable(uint size)
    {
        if (size >= TableSize || _isOff)
            return;
        _isOff = _tellsSize = true;
        _oldest = _added; // the client drops them all
        _size = 0;
        _dateOf = -1;
        foreach (ref Known known in _types.AsSpan())
            known.StartDate = -1; // it names what they held
    }

    /// <summary>The bytes this takes at most, with a type of <paramref name="contentType"/> bytes.</summary>
    public static int MostBytes(int contentType) => 96 + contentType;

    /// <summary>The number of this type, if it was told already: it is one that a response may have then. Below 0: it was not, or is not kept.</summary>
    public int TypeOf(ReadOnlySpan<byte> contentType)
    {
        for (int i = 0; i < _typeCount; i++)
        {
            if (contentType.SequenceEqual(_types[i].Value))
                return i;
        }

        return -1;
    }

    /// <summary>Writes the fields of a head.</summary>
    /// <param name="span">Where to, of <see cref="MostBytes"/> at least.</param>
    /// <param name="status">Of the response.</param>
    /// <param name="contentType">That of its body, or nothing.</param>
    /// <param name="length">That of its body, or -1: it is not told.</param>
    /// <param name="now">The second that it is (<see cref="Clock.Now"/>).</param>
    public int Write(Span<byte> span, int status, ReadOnlySpan<byte> contentType, long length, Clock.Stamp now) => Write(span, status, contentType, TypeOf(contentType), length, now);

    /// <summary>The same, for who knows the number of the type already (<see cref="TypeOf"/>).</summary>
    public int Write(Span<byte> span, int status, ReadOnlySpan<byte> contentType, int type, long length, Clock.Stamp now)
    {
        if (type >= 0 && status == 200)
        {
            ref Known known = ref _types[type];
            if (known.StartAdded == _added && known.StartDate == now.Number)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(span, known.Start);
                return length < 0 ? known.StartLength : WriteLengthOfBody(span, known.StartLength, length);
            }
        }

        return WriteAnew(span, status, contentType, type, length, now);
    }

    private int WriteAnew(Span<byte> span, int status, ReadOnlySpan<byte> contentType, int type, long length, Clock.Stamp now)
    {
        int at = 0;
        if (_tellsSize)
        {
            _tellsSize = false;
            span[at++] = 0x20;
        }

        if (status == 200)
        {
            span[at++] = 0x88;
        }
        else
        {
            span[at++] = 0x08;
            span[at++] = 3;
            span[at++] = (byte)('0' + status / 100);
            span[at++] = (byte)('0' + status / 10 % 10);
            span[at++] = (byte)('0' + status % 10);
        }

        if (_dateOf == now.Number && _date >= _oldest)
        {
            at = WriteIndex(span, at, _date);
        }
        else
        {
            at = WriteNew(span, at, Date, 4, now.Date, out _date);
            _dateOf = _isOff ? -1 : now.Number;
        }

        int added = _added;
        if (!contentType.IsEmpty)
            at = WriteType(span, at, contentType, type);
        if (status == 200 && type >= 0 && at <= sizeof(ulong) && added == _added && !_isOff)
            Keep(ref _types[type], span[..at], now.Number);
        return length < 0 ? at : WriteLengthOfBody(span, at, length);
    }

    private void Keep(ref Known known, ReadOnlySpan<byte> start, long date)
    {
        Span<byte> kept = stackalloc byte[sizeof(ulong)];
        kept.Clear();
        start.CopyTo(kept);
        known.Start = BinaryPrimitives.ReadUInt64LittleEndian(kept);
        (known.StartLength, known.StartAdded, known.StartDate) = (start.Length, _added, date);
    }

    private static int WriteLengthOfBody(Span<byte> span, int at, long length)
    {
        span[at] = 0x0F;
        span[at + 1] = ContentLength - 15;
        if (length < 10)
        {
            span[at + 2] = 1;
            span[at + 3] = (byte)('0' + length);
            return at + 4;
        }

        System.Buffers.Text.Utf8Formatter.TryFormat(length, span[(at + 3)..], out int digits);
        span[at + 2] = (byte)digits;
        return at + 3 + digits;
    }

    private int WriteType(Span<byte> span, int at, ReadOnlySpan<byte> contentType, int type)
    {
        if (type >= 0)
        {
            ref Known known = ref _types[type];
            return known.Number >= _oldest ? WriteIndex(span, at, known.Number) : WriteNew(span, at, ContentType, 12, contentType, out known.Number);
        }

        if (_isOff || _typeCount == MostTypes)
        {
            span[at] = 0x0F;
            span[at + 1] = ContentType - 15;
            at = WriteLength(span, at + 2, contentType.Length);
            contentType.CopyTo(span[at..]);
            return at + contentType.Length;
        }

        ref Known added = ref _types[_typeCount++];
        added.Value = contentType.ToArray();
        return WriteNew(span, at, ContentType, 12, contentType, out added.Number);
    }

    /// <summary>One more field, not kept.</summary>
    public static int WriteField(Span<byte> span, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        span[0] = 0;
        int at = WriteLength(span, 1, name.Length);
        name.CopyTo(span[at..]);
        at = WriteLength(span, at + name.Length, value.Length);
        value.CopyTo(span[at..]);
        return at + value.Length;
    }

    private static int WriteLength(Span<byte> span, int at, int length)
    {
        if (length < 0x7F)
        {
            span[at] = (byte)length;
            return at + 1;
        }

        span[at++] = 0x7F;
        for (length -= 0x7F; length >= 0x80; length >>= 7)
            span[at++] = (byte)(length | 0x80);
        span[at] = (byte)length;
        return at + 1;
    }

    private int WriteIndex(Span<byte> span, int at, int number)
    {
        int index = StaticEntries + (_added - number);
        if (index < 0x7F)
        {
            span[at] = (byte)(0x80 | index);
            return at + 1;
        }

        span[at] = 0xFF;
        span[at + 1] = (byte)(index - 0x7F); // 61 + 128 entries at most: one byte
        return at + 2;
    }

    private int WriteNew(Span<byte> span, int at, int nameIndex, int nameLength, ReadOnlySpan<byte> value, out int number)
    {
        number = -1;
        if (_isOff)
        {
            span[at] = 0x0F;
            span[at + 1] = (byte)(nameIndex - 15);
            at = WriteLength(span, at + 2, value.Length);
        }
        else
        {
            span[at] = (byte)(0x40 | nameIndex);
            at = WriteLength(span, at + 1, value.Length);
            int size = nameLength + value.Length + Overhead;
            while (_size + size > TableSize)
                _size -= _sizes[_oldest++ % _sizes.Length];
            number = _added++;
            _sizes[number % _sizes.Length] = size;
            _size += size;
        }

        value.CopyTo(span[at..]);
        return at + value.Length;
    }
}
