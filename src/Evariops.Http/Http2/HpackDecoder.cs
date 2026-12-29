using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http2;

/// <summary>The headers of a connection's requests (RFC 7541): the table of the protocol, and the integers and strings it is told with.</summary>
internal sealed class HpackDecoder
{
    public const int TableSize = 4096;
    private const int Overhead = 32;

    private struct Entry
    {
        public int At;
        public ushort NameLength, ValueLength;
        public FieldKind Kind;
        public bool IsValueValid;
    }

    private static readonly byte[] s_staticBytes;
    private static readonly Entry[] s_static;

    private readonly Entry[] _entries = new Entry[TableSize / Overhead]; // a ring, the newest at _newest
    private readonly byte[] _bytes = new byte[TableSize * 2]; // of the entries, one after the other, never cut at the end
    private int _newest = -1, _count, _size, _most = TableSize, _writeAt;

    static HpackDecoder()
    {
        string[] fields =
        [
            ":authority", "", ":method", "GET", ":method", "POST", ":path", "/", ":path", "/index.html", ":scheme", "http", ":scheme", "https",
            ":status", "200", ":status", "204", ":status", "206", ":status", "304", ":status", "400", ":status", "404", ":status", "500",
            "accept-charset", "", "accept-encoding", "gzip, deflate", "accept-language", "", "accept-ranges", "", "accept", "",
            "access-control-allow-origin", "", "age", "", "allow", "", "authorization", "", "cache-control", "", "content-disposition", "",
            "content-encoding", "", "content-language", "", "content-length", "", "content-location", "", "content-range", "", "content-type", "",
            "cookie", "", "date", "", "etag", "", "expect", "", "expires", "", "from", "", "host", "", "if-match", "", "if-modified-since", "",
            "if-none-match", "", "if-range", "", "if-unmodified-since", "", "last-modified", "", "link", "", "location", "", "max-forwards", "",
            "proxy-authenticate", "", "proxy-authorization", "", "range", "", "referer", "", "refresh", "", "retry-after", "", "server", "",
            "set-cookie", "", "strict-transport-security", "", "transfer-encoding", "", "user-agent", "", "vary", "", "via", "", "www-authenticate", "",
        ];
        s_static = new Entry[fields.Length / 2];
        var bytes = new List<byte>();
        for (int i = 0; i < s_static.Length; i++)
        {
            byte[] name = Encoding.ASCII.GetBytes(fields[i * 2]), value = Encoding.ASCII.GetBytes(fields[i * 2 + 1]);
            s_static[i] = new Entry { At = bytes.Count, NameLength = (ushort)name.Length, ValueLength = (ushort)value.Length, Kind = KindOf(name), IsValueValid = true };
            bytes.AddRange(name);
            bytes.AddRange(value);
        }

        s_staticBytes = [.. bytes];
    }

    public static FieldKind KindOf(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty)
            return FieldKind.NotValid;
        if (name[0] == ':')
        {
            return name.SequenceEqual(":method"u8) ? FieldKind.Method : name.SequenceEqual(":path"u8) ? FieldKind.Path
                : name.SequenceEqual(":scheme"u8) ? FieldKind.Scheme : name.SequenceEqual(":authority"u8) ? FieldKind.Authority : FieldKind.UnknownPseudo;
        }

        if (!Grammar.IsLowercaseToken(name))
            return FieldKind.NotValid;
        return name.Length switch
        {
            2 when name.SequenceEqual("te"u8) => FieldKind.Te,
            7 when name.SequenceEqual("upgrade"u8) => FieldKind.OfConnection,
            10 when name.SequenceEqual("connection"u8) || name.SequenceEqual("keep-alive"u8) => FieldKind.OfConnection,
            14 when name.SequenceEqual("content-length"u8) => FieldKind.ContentLength,
            16 when name.SequenceEqual("proxy-connection"u8) => FieldKind.OfConnection,
            17 when name.SequenceEqual("transfer-encoding"u8) => FieldKind.OfConnection,
            _ => FieldKind.Other,
        };
    }

    /// <summary>Reads a whole block, and gives each of its fields to <paramref name="fields"/>.</summary>
    public void Decode(ReadOnlySpan<byte> block, IFieldSink fields)
    {
        bool isFirst = true;
        Head head = fields.Head;
        for (int i = 0; i < block.Length;)
        {
            int b = block[i];
            if (b >= 0x80)
            {
                int index = b & 0x7F;
                i++;
                if (index == 0x7F)
                    index = ReadRest(block, ref i, 0x7F);
                Indexed(index, head, fields);
                isFirst = false;
                continue;
            }

            if ((b & 0xE0) == 0x20)
            {
                i++;
                int size = b & 0x1F;
                if (size == 0x1F)
                    size = ReadRest(block, ref i, 0x1F);
                if (!isFirst || size > TableSize)
                    throw new HeaderBlockException("The size of the table changes where it cannot.");
                _most = size;
                Evict(0);
                continue;
            }

            isFirst = false;
            bool isAdded = (b & 0x40) != 0;
            int mask = isAdded ? 0x3F : 0x0F, nameIndex = b & mask;
            i++;
            if (nameIndex == mask)
                nameIndex = ReadRest(block, ref i, mask);
            Literal(block, ref i, nameIndex, isAdded, head, fields);
        }
    }

    private static int ReadRest(ReadOnlySpan<byte> block, ref int i, int value)
    {
        for (int shift = 0; ; shift += 7)
        {
            if (i >= block.Length || shift > 21)
                throw new HeaderBlockException("An integer is cut, or too large.");
            int b = block[i++];
            value += (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;
        }
    }

    private ref readonly Entry Find(int index, out byte[] bytes)
    {
        if (index <= 0)
            throw new HeaderBlockException("An index is out of the table.");
        if (index <= s_static.Length)
        {
            bytes = s_staticBytes;
            return ref s_static[index - 1];
        }

        index -= s_static.Length + 1;
        if (index >= _count)
            throw new HeaderBlockException("An index is out of the table.");
        bytes = _bytes;
        int at = _newest - index;
        return ref _entries[at < 0 ? at + _entries.Length : at];
    }

    private void Indexed(int index, Head head, IFieldSink fields)
    {
        ref readonly Entry entry = ref Find(index, out byte[] bytes);
        int length = entry.NameLength + entry.ValueLength;
        if (!fields.Counts(length))
            return;
        int at = head.Used;
        head.Ensure(at + length);
        bytes.AsSpan(entry.At, length).CopyTo(head.Bytes.AsSpan(at));
        head.Used = at + length;
        fields.Add(entry.Kind, at, entry.NameLength, at + entry.NameLength, entry.ValueLength, entry.IsValueValid);
    }

    private void Literal(ReadOnlySpan<byte> block, ref int i, int nameIndex, bool isAdded, Head head, IFieldSink fields)
    {
        int at = head.Used, nameLength;
        FieldKind kind;
        if (nameIndex != 0)
        {
            ref readonly Entry entry = ref Find(nameIndex, out byte[] bytes);
            nameLength = entry.NameLength;
            kind = entry.Kind;
            head.Ensure(at + nameLength);
            bytes.AsSpan(entry.At, nameLength).CopyTo(head.Bytes.AsSpan(at));
        }
        else
        {
            nameLength = ReadString(block, ref i, head, at);
            kind = KindOf(head.Bytes.AsSpan(at, nameLength));
        }

        int valueLength = ReadString(block, ref i, head, at + nameLength);
        bool isValid = Grammar.IsValue(head.Bytes.AsSpan(at + nameLength, valueLength));
        if (isAdded)
            Add(head.Bytes.AsSpan(at, nameLength + valueLength), nameLength, kind, isValid);
        if (!fields.Counts(nameLength + valueLength))
            return;
        head.Used = at + nameLength + valueLength;
        fields.Add(kind, at, nameLength, at + nameLength, valueLength, isValid);
    }

    /// <summary>A string, written to the head at <paramref name="at"/>, which is not moved forward.</summary>
    private static int ReadString(ReadOnlySpan<byte> block, ref int i, Head head, int at)
    {
        if (i >= block.Length)
            throw new HeaderBlockException("A string is missing.");
        bool isHuffman = (block[i] & 0x80) != 0;
        int length = block[i++] & 0x7F;
        if (length == 0x7F)
            length = ReadRest(block, ref i, 0x7F);
        if (length > block.Length - i)
            throw new HeaderBlockException("A string is cut.");
        ReadOnlySpan<byte> text = block.Slice(i, length);
        i += length;
        if (!isHuffman)
        {
            head.Ensure(at + length);
            text.CopyTo(head.Bytes.AsSpan(at));
            return length;
        }

        head.Ensure(at + length * 8 / 5 + 1); // the shortest code has 5 bits
        return Huffman.Decode(text, head.Bytes.AsSpan(at));
    }

    private void Add(ReadOnlySpan<byte> field, int nameLength, FieldKind kind, bool isValid)
    {
        int size = field.Length + Overhead;
        Evict(size);
        if (size > _most)
            return; // larger than the table: it is empty now, and that is no error
        if (_writeAt + field.Length > _bytes.Length)
            _writeAt = 0; // twice the size of the table: what lives does not reach here
        field.CopyTo(_bytes.AsSpan(_writeAt));
        if (++_newest == _entries.Length)
            _newest = 0;
        _entries[_newest] = new Entry { At = _writeAt, NameLength = (ushort)nameLength, ValueLength = (ushort)(field.Length - nameLength), Kind = kind, IsValueValid = isValid };
        _writeAt += field.Length;
        _count++;
        _size += size;
    }

    private void Evict(int needed)
    {
        while (_count > 0 && _size + needed > _most)
        {
            int oldest = _newest - (_count - 1);
            ref Entry entry = ref _entries[oldest < 0 ? oldest + _entries.Length : oldest];
            _size -= entry.NameLength + entry.ValueLength + Overhead;
            _count--;
        }
    }
}
