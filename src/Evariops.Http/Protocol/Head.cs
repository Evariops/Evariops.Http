using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>
/// The head of a request in memory of its own: the bytes, and where each part of them is. It outlives what the connection received them
/// into, so that a request that waits holds none of that. Rented by the thread that serves the request, for as long as it lasts.
/// </summary>
internal sealed class Head
{
    public const int MostFields = 100;
    private const int Large = 33 * 1024; // from there on, it grows by less at a time: most of what such a head has is there already

    internal struct Field
    {
        public int Name, NameLength, Value, ValueLength;
    }

    public byte[] Bytes = new byte[1024];
    public int Used;
    public Field[] Fields = new Field[16];
    public int Count;

    /// <summary>Those that came behind the body, in the same bytes: none, for most requests.</summary>
    private Field[]? _trailers;
    private int _trailerCount;

    public int TrailerCount => _trailerCount;

    [ThreadStatic]
    private static Stack<Head>? t_free;

    public static Head Rent() => (t_free ??= new Stack<Head>()).TryPop(out Head? head) ? head : new Head();

    public void Return()
    {
        Used = Count = _trailerCount = 0;
        Stack<Head> free = t_free ??= new Stack<Head>();
        if (free.Count < 64 && Bytes.Length <= 8192)
            free.Push(this);
    }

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

    public void AddTrailer(int name, int nameLength, int value, int valueLength)
    {
        if (_trailerCount == MostFields)
            RequestException.Throw(431, "Too many trailers.");
        Field[] trailers = _trailers ??= new Field[4];
        if (_trailerCount == trailers.Length)
            Array.Resize(ref _trailers, Math.Min(_trailerCount * 2, MostFields));
        _trailers[_trailerCount++] = new Field { Name = name, NameLength = nameLength, Value = value, ValueLength = valueLength };
    }

    public bool TryGetTrailer(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => TryGet(_trailers.AsSpan(0, _trailerCount), name, out value);

    public ReadOnlySpan<byte> NameOf(in Field field) => Bytes.AsSpan(field.Name, field.NameLength);
    public ReadOnlySpan<byte> ValueOf(in Field field) => Bytes.AsSpan(field.Value, field.ValueLength);

    /// <summary>The first field of that name, whatever its case.</summary>
    public bool TryGet(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value) => TryGet(Fields.AsSpan(0, Count), name, out value);

    private bool TryGet(ReadOnlySpan<Field> fields, ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly Field field in fields)
        {
            if (field.NameLength == name.Length && Ascii.EqualsIgnoreCase(NameOf(field), name))
            {
                value = ValueOf(field);
                return true;
            }
        }

        value = default;
        return false;
    }
}
