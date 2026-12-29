using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>
/// The head of a request in memory of its own: the bytes, and where each part of them is. It outlives what the connection received them
/// into, so that a request that waits holds none of that. Rented by the thread that serves the request, for as long as it lasts.
/// </summary>
internal sealed class Head
{
    public const int MostBytes = 32 * 1024, MostFields = 100, MostTarget = 8 * 1024;

    internal struct Field
    {
        public int Name, NameLength, Value, ValueLength;
    }

    public byte[] Bytes = new byte[1024];
    public int Used;
    public Field[] Fields = new Field[16];
    public int Count;

    [ThreadStatic]
    private static Stack<Head>? t_free;

    public static Head Rent() => (t_free ??= new Stack<Head>()).TryPop(out Head? head) ? head : new Head();

    public void Return()
    {
        Used = Count = 0;
        Stack<Head> free = t_free ??= new Stack<Head>();
        if (free.Count < 64 && Bytes.Length <= 8192)
            free.Push(this);
    }

    public void Ensure(int size)
    {
        if (Bytes.Length < size)
            Array.Resize(ref Bytes, Math.Max(size, Math.Min(Bytes.Length * 2, MostBytes + 1024)));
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

    public ReadOnlySpan<byte> NameOf(in Field field) => Bytes.AsSpan(field.Name, field.NameLength);
    public ReadOnlySpan<byte> ValueOf(in Field field) => Bytes.AsSpan(field.Value, field.ValueLength);

    /// <summary>The first field of that name, whatever its case.</summary>
    public bool TryGet(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly Field field in Fields.AsSpan(0, Count))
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
