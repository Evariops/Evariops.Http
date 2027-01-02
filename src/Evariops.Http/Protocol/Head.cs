using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Http.Buffers;

namespace Evariops.Http.Protocol;

/// <summary>
/// The head of a request in memory of its own: the bytes, and where each part of them is. It outlives what the connection received them
/// into, so that a request that waits holds none of that. Rented for as long as the request lasts, or the row of those that came together.
/// </summary>
internal sealed class Head
{
    public const int MostFields = 100;
    private const int Large = 33 * 1024; // from there on, it grows by less at a time: most of what such a head has is there already

    internal struct Field
    {
        public int Name, NameLength, Value, ValueLength;
    }

    /// <summary>The bytes that one has room for, unless it has to hold more.</summary>
    public const int UsualSize = 1024;

    public Head()
        : this(new byte[UsualSize], new Field[16])
    {
    }

    private Head(byte[] bytes, Field[] fields) => (Bytes, Fields) = (bytes, fields);

    public byte[] Bytes;
    public int Used;
    public Field[] Fields;
    public int Count;

    /// <summary>Those that came behind the body, in the same bytes: none, for most requests.</summary>
    private Field[]? _trailers;
    private int _trailerCount;

    public int TrailerCount => _trailerCount;

    /// <summary>
    /// The cookies of a client that cuts them into several fields, to compress each by itself, as browsers do over HTTP/2 and HTTP/3 (RFC 9113, 8.2.3): those behind the first, which is among the fields. To a handler they
    /// are one field, that is put together once somebody reads it whole, and for nobody else.
    /// </summary>
    private Field[]? _crumbs;
    private int _crumbCount, _cookieAt = -1;
    private byte[]? _cookies;

    /// <summary>All the fields that came, each piece of the cookies being one.</summary>
    public int CameCount => Count + _crumbCount;

    private static readonly Spare<Head> s_spare = new(static () => new Head(), most: 64, crates: 64); // 3 MB, when so many requests were there at once, and until a full collection

    public static Head Rent() => s_spare.Take();

    /// <summary>Nothing is there any more of the request that it was of.</summary>
    public void Clear()
    {
        Used = Count = _trailerCount = _crumbCount = 0;
        _cookieAt = -1;
        _cookies = null;
    }

    /// <summary>A copy of what it holds, in as much memory as that takes.</summary>
    public Head Copy() => new(Bytes.AsSpan(0, Used).ToArray(), Fields.AsSpan(0, Count).ToArray()) { Used = Used, Count = Count, _cookieAt = _cookieAt };

    /// <summary>Whether a copy has all that it holds: nothing came behind its body, nor were its cookies cut.</summary>
    public bool IsPlain => _crumbCount == 0 && _trailerCount == 0;

    /// <summary>What a copy takes.</summary>
    public int UsedSize => Used + Count * Unsafe.SizeOf<Field>();

    /// <summary>Takes what such a copy holds, or has it take this, in the place of what was there.</summary>
    public void CopyFrom(Head other)
    {
        Ensure(other.Used);
        if (Fields.Length < other.Count)
            Fields = new Field[Math.Max(other.Count, Fields.Length * 2)];
        other.Bytes.AsSpan(0, other.Used).CopyTo(Bytes);
        other.Fields.AsSpan(0, other.Count).CopyTo(Fields);
        (Used, Count, _cookieAt) = (other.Used, other.Count, other._cookieAt);
    }

    /// <summary>The memory that it takes.</summary>
    public int Size => Bytes.Length + Fields.Length * Unsafe.SizeOf<Field>();

    public void Return()
    {
        Clear();
        if (IsWorthKeeping)
            s_spare.Give(this);
    }

    /// <summary>Whether another request may have its memory: that of a large one would be kept for small ones.</summary>
    public bool IsWorthKeeping => Bytes.Length <= 8192;

    public void Ensure(int size)
    {
        if (Bytes.Length < size)
            Array.Resize(ref Bytes, Math.Max(size, Math.Min(Bytes.Length * 2, Math.Max(Large, Bytes.Length + Bytes.Length / 4))));
    }

    public void Add(int name, int nameLength, int value, int valueLength)
    {
        if (Count == Fields.Length)
        {
            if (Count >= MostFields)
                RequestException.Throw(431, "Too many header fields.");
            Array.Resize(ref Fields, Math.Min(Count * 2, MostFields));
        }

        Fields[Count++] = new Field { Name = name, NameLength = nameLength, Value = value, ValueLength = valueLength };
    }

    /// <summary>The cookies, or a piece of them.</summary>
    public void AddCookies(int name, int nameLength, int value, int valueLength)
    {
        if (_cookieAt < 0)
        {
            _cookieAt = Count;
            Add(name, nameLength, value, valueLength);
            return;
        }

        Field[] crumbs = _crumbs ??= new Field[8];
        if (_crumbCount == crumbs.Length)
            Array.Resize(ref _crumbs, _crumbCount * 2);
        _crumbs[_crumbCount++] = new Field { Name = name, NameLength = nameLength, Value = value, ValueLength = valueLength };
    }

    public void AddTrailer(int name, int nameLength, int value, int valueLength)
    {
        if (_trailerCount == MostFields)
            RequestException.Throw(431, "Too many trailers.");
        Field[] trailers = _trailers ??= new Field[4];
        if (_trailerCount == trailers.Length)
            Array.Resize(ref _trailers, Math.Min(_trailerCount * 2, MostFields));
        _trailers[_trailerCount++] = new Field { Name = name, NameLength = nameLength, Value = value, ValueLength = valueLength };
    }

    public bool TryGetTrailer(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        int at = Find(_trailers.AsSpan(0, _trailerCount), name);
        value = at < 0 ? default : ValueOf(_trailers![at]);
        return at >= 0;
    }

    public ReadOnlySpan<byte> NameOf(in Field field) => Bytes.AsSpan(field.Name, field.NameLength);
    public ReadOnlySpan<byte> ValueOf(in Field field) => Bytes.AsSpan(field.Value, field.ValueLength);

    /// <summary>The field of that name, whatever its case: the value of one that came in several lines is all of theirs (RFC 9110, 5.2).</summary>
    public bool TryGet(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        ReadOnlySpan<Field> fields = Fields.AsSpan(0, Count);
        int at = Find(fields, name);
        if (at < 0)
        {
            value = default;
            return false;
        }

        value = ValueAt(at);
        if (Find(fields[(at + 1)..], name) >= 0)
            value = Join(fields[at..], name);
        return true;
    }

    /// <summary>In memory of its own, and for who asks for such a field alone: hardly any client sends one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[] Join(ReadOnlySpan<Field> fields, ReadOnlySpan<byte> name)
    {
        var joined = new ArrayBufferWriter<byte>();
        for (int at = 0, next = 0; next >= 0; at += next + 1)
        {
            if (at > 0)
                joined.Write(", "u8);
            joined.Write(ValueOf(fields[at]));
            next = Find(fields[(at + 1)..], name);
        }

        return joined.WrittenSpan.ToArray();
    }

    /// <summary>The value of a field, by its place among them.</summary>
    public ReadOnlySpan<byte> ValueAt(int index) => _crumbCount > 0 && index == _cookieAt ? _cookies ??= JoinCookies() : ValueOf(Fields[index]);

    private int Find(ReadOnlySpan<Field> fields, ReadOnlySpan<byte> name)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            ref readonly Field field = ref fields[i];
            if (field.NameLength == name.Length && Ascii.EqualsIgnoreCase(NameOf(field), name))
                return i;
        }

        return -1;
    }

    /// <summary>In memory of its own: the bytes of the head may be growing by then, for what comes behind the body.</summary>
    private byte[] JoinCookies()
    {
        ReadOnlySpan<Field> crumbs = _crumbs.AsSpan(0, _crumbCount);
        int length = Fields[_cookieAt].ValueLength;
        foreach (ref readonly Field crumb in crumbs)
            length += 2 + crumb.ValueLength;
        var joined = new byte[length];
        ValueOf(Fields[_cookieAt]).CopyTo(joined);
        int at = Fields[_cookieAt].ValueLength;
        foreach (ref readonly Field crumb in crumbs)
        {
            "; "u8.CopyTo(joined.AsSpan(at));
            ValueOf(crumb).CopyTo(joined.AsSpan(at + 2));
            at += 2 + crumb.ValueLength;
        }

        return joined;
    }

    /// <summary>One cookie, as it was sent. The others are gone over, and nothing is made of them. Of two of the same name, the first: that of the longer path (RFC 6265, 5.4).</summary>
    public bool TryGetCookie(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        value = default;
        int at = _cookieAt >= 0 ? _cookieAt : Find(Fields.AsSpan(0, Count), "cookie"u8);
        if (at < 0)
            return false;
        if (TryFindCookie(ValueOf(Fields[at]), name, out value))
            return true;
        foreach (ref readonly Field crumb in _crumbs.AsSpan(0, _crumbCount))
        {
            if (TryFindCookie(ValueOf(crumb), name, out value))
                return true;
        }

        return false;
    }

    private static bool TryFindCookie(ReadOnlySpan<byte> cookies, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        while (!cookies.IsEmpty)
        {
            int end = cookies.IndexOf((byte)';');
            ReadOnlySpan<byte> cookie = Grammar.Trim(end < 0 ? cookies : cookies[..end]);
            if (cookie.Length > name.Length && cookie[name.Length] == '=' && cookie.StartsWith(name))
            {
                value = cookie[(name.Length + 1)..];
                return true;
            }

            cookies = end < 0 ? default : cookies[(end + 1)..];
        }

        value = default;
        return false;
    }
}
