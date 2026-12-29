using System.Buffers.Binary;
using System.Text;

namespace Evariops.Http.Tests.Http2;

/// <summary>The frames of a client of HTTP/2, as few as a test needs, and those that it got.</summary>
internal static class FrameClient
{
    public const byte Data = 0, Headers = 1, RstStream = 3, Settings = 4, Ping = 6, GoAway = 7, WindowUpdate = 8;
    public const byte EndStream = 1, EndHeaders = 4;

    public static byte[] Preface => [.. "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8, .. Frame(Settings, 0, 0, [])];

    public static byte[] Frame(byte type, byte flags, int stream, byte[] payload)
    {
        var frame = new byte[9 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, (payload.Length << 8) | type);
        frame[4] = flags;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), stream);
        payload.CopyTo(frame, 9);
        return frame;
    }

    public static byte[] Get(int stream, string path) =>
        Frame(Headers, EndStream | EndHeaders, stream, [0x82, 0x86, .. Literal(":path", path), .. Literal(":authority", "a")]);

    /// <summary>A field that is not kept in the table.</summary>
    public static byte[] Literal(string name, string value) =>
        [0, (byte)name.Length, .. Encoding.ASCII.GetBytes(name), (byte)value.Length, .. Encoding.ASCII.GetBytes(value)];

    public static List<(byte Type, byte Flags, int Stream, byte[] Payload)> Read(byte[] bytes)
    {
        var frames = new List<(byte, byte, int, byte[])>();
        for (int at = 0; at + 9 <= bytes.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at)) >>> 8;
            frames.Add((bytes[at + 3], bytes[at + 4], BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 5)), bytes[(at + 9)..(at + 9 + length)]));
            at += 9 + length;
        }

        return frames;
    }
}
