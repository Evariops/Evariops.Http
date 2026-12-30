using System.Text;
using Evariops.Http.Protocol;
using static Evariops.Http.Protocol.FieldCoding;

namespace Evariops.Http.Http3;

/// <summary>
/// The headers of requests over HTTP/3 (RFC 9204). The table that a client may add fields to has no room here, and it is told so: its requests take some
/// more bytes, none has to wait for what another stream was to bring, and a connection holds nothing for it.
/// </summary>
internal static class QpackDecoder
{
    private struct Entry
    {
        public int At;
        public ushort NameLength, ValueLength;
        public FieldKind Kind;
    }

    private static readonly byte[] s_bytes;
    private static readonly Entry[] s_table;

    static QpackDecoder()
    {
        string[] fields =
        [
            ":authority", "", ":path", "/", "age", "0", "content-disposition", "", "content-length", "0", "cookie", "", "date", "", "etag", "",
            "if-modified-since", "", "if-none-match", "", "last-modified", "", "link", "", "location", "", "referer", "", "set-cookie", "",
            ":method", "CONNECT", ":method", "DELETE", ":method", "GET", ":method", "HEAD", ":method", "OPTIONS", ":method", "POST", ":method", "PUT",
            ":scheme", "http", ":scheme", "https", ":status", "103", ":status", "200", ":status", "304", ":status", "404", ":status", "503",
            "accept", "*/*", "accept", "application/dns-message", "accept-encoding", "gzip, deflate, br", "accept-ranges", "bytes",
            "access-control-allow-headers", "cache-control", "access-control-allow-headers", "content-type", "access-control-allow-origin", "*",
            "cache-control", "max-age=0", "cache-control", "max-age=2592000", "cache-control", "max-age=604800", "cache-control", "no-cache",
            "cache-control", "no-store", "cache-control", "public, max-age=31536000", "content-encoding", "br", "content-encoding", "gzip",
            "content-type", "application/dns-message", "content-type", "application/javascript", "content-type", "application/json",
            "content-type", "application/x-www-form-urlencoded", "content-type", "image/gif", "content-type", "image/jpeg",
            "content-type", "image/png", "content-type", "text/css", "content-type", "text/html; charset=utf-8", "content-type", "text/plain",
            "content-type", "text/plain;charset=utf-8", "range", "bytes=0-", "strict-transport-security", "max-age=31536000",
            "strict-transport-security", "max-age=31536000; includesubdomains",
            "strict-transport-security", "max-age=31536000; includesubdomains; preload", "vary", "accept-encoding", "vary", "origin",
            "x-content-type-options", "nosniff", "x-xss-protection", "1; mode=block", ":status", "100", ":status", "204", ":status", "206",
            ":status", "302", ":status", "400", ":status", "403", ":status", "421", ":status", "425", ":status", "500", "accept-language", "",
            "access-control-allow-credentials", "FALSE", "access-control-allow-credentials", "TRUE", "access-control-allow-headers", "*",
            "access-control-allow-methods", "get", "access-control-allow-methods", "get, post, options", "access-control-allow-methods", "options",
            "access-control-expose-headers", "content-length", "access-control-request-headers", "content-type",
            "access-control-request-method", "get", "access-control-request-method", "post", "alt-svc", "clear", "authorization", "",
            "content-security-policy", "script-src 'none'; object-src 'none'; base-uri 'none'", "early-data", "1", "expect-ct", "", "forwarded", "",
            "if-range", "", "origin", "", "purpose", "prefetch", "server", "", "timing-allow-origin", "*", "upgrade-insecure-requests", "1",
            "user-agent", "", "x-forwarded-for", "", "x-frame-options", "deny", "x-frame-options", "sameorigin",
        ];
        s_table = new Entry[fields.Length / 2];
        var bytes = new List<byte>();
        for (int i = 0; i < s_table.Length; i++)
        {
            byte[] name = Encoding.ASCII.GetBytes(fields[i * 2]), value = Encoding.ASCII.GetBytes(fields[i * 2 + 1]);
            s_table[i] = new Entry { At = bytes.Count, NameLength = (ushort)name.Length, ValueLength = (ushort)value.Length, Kind = FieldKinds.Of(name) };
            bytes.AddRange(name);
            bytes.AddRange(value);
        }

        s_bytes = [.. bytes];
    }

    /// <summary>Reads a whole block, and gives each of its fields to <paramref name="fields"/>.</summary>
    public static void Decode(ReadOnlySpan<byte> block, IFieldSink fields)
    {
        if (block.Length < 2)
            throw new HeaderBlockException("A block is cut.");
        if (block[0] != 0 || (block[1] & 0x80) != 0)
            throw OfNoTable(); // it needs entries, or counts from before the first
        int i = 2;
        if (block[1] == 0x7F)
            ReadRest(block, ref i, 0x7F); // where it counts from, which nothing uses
        Head head = fields.Head;
        while (i < block.Length)
        {
            int b = block[i];
            if (b >= 0x80)
            {
                if ((b & 0x40) == 0)
                    throw OfNoTable();
                i++;
                Indexed(IndexOf(block, ref i, b, 0x3F), head, fields);
            }
            else if (b >= 0x40)
            {
                if ((b & 0x10) == 0)
                    throw OfNoTable();
                i++;
                ref readonly Entry entry = ref s_table[IndexOf(block, ref i, b, 0x0F)];
                head.Ensure(head.Used + entry.NameLength);
                s_bytes.AsSpan(entry.At, entry.NameLength).CopyTo(head.Bytes.AsSpan(head.Used));
                Value(block, ref i, entry.NameLength, entry.Kind, head, fields);
            }
            else if (b >= 0x20)
            {
                int length = ReadString(block, ref i, head, head.Used, mask: 0x07);
                Value(block, ref i, length, FieldKinds.Of(head.Bytes.AsSpan(head.Used, length)), head, fields);
            }
            else
            {
                throw OfNoTable();
            }
        }
    }

    private static HeaderBlockException OfNoTable() => new("A field is said to be in a table that has no room.");

    private static int IndexOf(ReadOnlySpan<byte> block, ref int i, int b, int mask)
    {
        int index = b & mask;
        if (index == mask)
            index = ReadRest(block, ref i, mask);
        return index < s_table.Length ? index : throw new HeaderBlockException("An index is out of the table.");
    }

    private static void Indexed(int index, Head head, IFieldSink fields)
    {
        ref readonly Entry entry = ref s_table[index];
        int length = entry.NameLength + entry.ValueLength;
        if (!fields.Counts(length))
            return;
        int at = head.Used;
        head.Ensure(at + length);
        s_bytes.AsSpan(entry.At, length).CopyTo(head.Bytes.AsSpan(at));
        head.Used = at + length;
        fields.Add(entry.Kind, at, entry.NameLength, at + entry.NameLength, entry.ValueLength, isValueValid: true);
    }

    /// <summary>The value of a field whose name is at the end of the head.</summary>
    private static void Value(ReadOnlySpan<byte> block, ref int i, int nameLength, FieldKind kind, Head head, IFieldSink fields)
    {
        int at = head.Used, valueLength = ReadString(block, ref i, head, at + nameLength);
        if (!fields.Counts(nameLength + valueLength))
            return;
        head.Used = at + nameLength + valueLength;
        fields.Add(kind, at, nameLength, at + nameLength, valueLength, Grammar.IsWholeValue(head.Bytes.AsSpan(at + nameLength, valueLength)));
    }
}
