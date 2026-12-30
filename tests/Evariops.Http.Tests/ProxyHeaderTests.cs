using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Text;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests;

/// <summary>What a proxy that carries TCP says of a connection, in the two versions of its protocol: read as it is written, and nothing else taken for it.</summary>
public sealed class ProxyHeaderTests
{
    private static readonly byte[] s_signature = "\r\n\r\n\0\r\nQUIT\n"u8.ToArray();

    /// <summary>One of the second version.</summary>
    /// <param name="command">Version and command: 0x21 is that of a client, 0x20 that of the proxy itself.</param>
    /// <param name="family">Family and transport: 0x11 is TCP over IPv4, 0x21 over IPv6.</param>
    /// <param name="rest">What follows.</param>
    internal static byte[] Binary(byte command, byte family, params byte[] rest)
    {
        byte[] length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)rest.Length);
        return [.. s_signature, command, family, .. length, .. rest];
    }

    /// <summary>The addresses of a connection to 10.0.0.9:443, or to ::9.</summary>
    internal static byte[] Addresses(string client)
    {
        IPEndPoint from = IPEndPoint.Parse(client);
        byte[] port = new byte[2], to = new byte[from.Address.GetAddressBytes().Length];
        BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)from.Port);
        (to[0], to[^1]) = (to.Length == 4 ? (byte)10 : (byte)0, 9);
        return [.. from.Address.GetAddressBytes(), .. to, .. port, 1, 0xBB];
    }

    private static byte[] More(byte type, params byte[] value) => [type, (byte)(value.Length >> 8), (byte)value.Length, .. value];

    private sealed class Piece : ReadOnlySequenceSegment<byte>
    {
        public Piece(ReadOnlyMemory<byte> memory, Piece? before = null)
        {
            Memory = memory;
            if (before is not null)
                (before.Next, RunningIndex) = (this, before.RunningIndex + before.Memory.Length);
        }
    }

    /// <summary>What is read of these bytes, whole and cut anywhere: a part of them is waited for, and is never taken for another.</summary>
    private static (ProxyHeader.Answer Answer, string? Client, bool IsTls) Read(byte[] bytes)
    {
        const string Behind = "GET / HTTP/1.1\r\n";
        ProxyHeader.Answer answer = ProxyHeader.Read(new ReadOnlySequence<byte>(bytes), out ProxyHeader header);
        if (answer != ProxyHeader.Answer.Whole)
            return (answer, header.Client?.ToString(), header.IsTls);
        Assert.Equal(bytes.Length, header.Length);
        for (int cut = 0; cut < bytes.Length; cut += bytes.Length > 1000 ? 97 : 1)
        {
            Assert.Equal(ProxyHeader.Answer.More, ProxyHeader.Read(new ReadOnlySequence<byte>(bytes.AsMemory(0, cut)), out _));
            var first = new Piece(bytes.AsMemory(0, cut));
            var second = new Piece((byte[])[.. bytes[cut..], .. Encoding.ASCII.GetBytes(Behind)], first);
            Assert.Equal(ProxyHeader.Answer.Whole, ProxyHeader.Read(new ReadOnlySequence<byte>(first, 0, second, second.Memory.Length), out ProxyHeader same));
            Assert.Equal((header.Length, header.Client, header.IsTls), (same.Length, same.Client, same.IsTls));
        }

        return (answer, header.Client?.ToString(), header.IsTls);
    }

    [Theory]
    [InlineData("PROXY TCP4 198.51.100.7 10.0.0.9 56324 443\r\n", "198.51.100.7:56324")]
    [InlineData("PROXY TCP4 255.255.255.255 255.255.255.255 65535 65535\r\n", "255.255.255.255:65535")]
    [InlineData("PROXY TCP4 0.0.0.0 0.0.0.0 0 0\r\n", "0.0.0.0:0")]
    [InlineData("PROXY TCP6 2001:db8::1 ::9 56324 443\r\n", "[2001:db8::1]:56324")]
    [InlineData("PROXY TCP6 2001:0DB8:0000:0000:0000:0000:0000:0001 0000:0000:0000:0000:0000:0000:0000:0009 65535 65535\r\n", "[2001:db8::1]:65535")]
    [InlineData("PROXY TCP6 ::ffff:198.51.100.7 ::9 1 2\r\n", "[::ffff:198.51.100.7]:1")]
    [InlineData("PROXY UNKNOWN\r\n", null)]
    [InlineData("PROXY UNKNOWN ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff 65535 65535\r\n", null)]
    [InlineData("PROXY UNKNOWN whatever it says\r\n", null)]
    public void A_line_says_where_the_client_is(string line, string? client) => Assert.Equal((ProxyHeader.Answer.Whole, client, false), Read(Encoding.ASCII.GetBytes(line)));

    [Theory]
    [InlineData("GET / HTTP/1.1\r\n")]
    [InlineData("G")]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")]
    [InlineData("\u0016\u0003\u0001")] // TLS
    [InlineData("proxy TCP4 1.1.1.1 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY\r\n")]
    [InlineData("PROXY \r\n")]
    [InlineData("PROXY TCP4\r\n")]
    [InlineData("PROXY TCP5 1.1.1.1 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY UNKNOWNS\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 1\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 1 2 3\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 1 2 \r\n")]
    [InlineData("PROXY TCP4  1.1.1.1 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 1 2\n\r\n")]
    [InlineData("PROXY TCP4 01.1.1.1 1.1.1.2 1 2\r\n")] // which some would read in base 8
    [InlineData("PROXY TCP4 1.1 1.1.1.2 1 2\r\n")]      // and .NET as 1.0.0.1
    [InlineData("PROXY TCP4 16843009 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY TCP4 1.1.1.256 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY TCP4 ::1 ::2 1 2\r\n")]
    [InlineData("PROXY TCP6 1.1.1.1 1.1.1.2 1 2\r\n")]
    [InlineData("PROXY TCP6 fe80::1%1 ::2 1 2\r\n")]
    [InlineData("PROXY TCP6 [::1] ::2 1 2\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 65536 2\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 1 02\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 -1 2\r\n")]
    [InlineData("PROXY TCP4 1.1.1.1 1.1.1.2 +1 2\r\n")]
    public void Another_line_is_none(string line) => Assert.Equal(ProxyHeader.Answer.Wrong, Read(Encoding.Latin1.GetBytes(line)).Answer);

    /// <summary>107 bytes, the end of the line included. Whoever sends more has none.</summary>
    [Fact]
    public void A_line_has_an_end()
    {
        string line = "PROXY UNKNOWN " + new string('a', 200);
        Assert.Equal(ProxyHeader.Answer.More, Read(Encoding.ASCII.GetBytes(line[..106])).Answer);
        Assert.Equal(ProxyHeader.Answer.Wrong, Read(Encoding.ASCII.GetBytes(line[..107])).Answer);
        Assert.Equal(ProxyHeader.Answer.Whole, Read(Encoding.ASCII.GetBytes(line[..105] + "\r\n")).Answer);
        Assert.Equal(ProxyHeader.Answer.Wrong, Read(Encoding.ASCII.GetBytes(line[..106] + "\r\n")).Answer);
    }

    [Fact]
    public void Bytes_say_where_the_client_is()
    {
        Assert.Equal((ProxyHeader.Answer.Whole, "198.51.100.7:56324", false), Read(Binary(0x21, 0x11, Addresses("198.51.100.7:56324"))));
        Assert.Equal((ProxyHeader.Answer.Whole, "[2001:db8::1]:56324", false), Read(Binary(0x21, 0x21, Addresses("[2001:db8::1]:56324"))));
    }

    /// <summary>The proxy asks for itself, or for somebody that it cannot name. Whatever else it says is passed over.</summary>
    [Fact]
    public void Bytes_may_say_nothing_of_a_client()
    {
        foreach (byte[] header in (byte[][])
        [
            Binary(0x20, 0x00), Binary(0x20, 0x11, Addresses("198.51.100.7:1")), Binary(0x20, 0xFF, 1, 2, 3), // LOCAL
            Binary(0x21, 0x00), Binary(0x21, 0x00, 1, 2, 3), Binary(0x21, 0x31, new byte[216]), Binary(0x21, 0x12, Addresses("198.51.100.7:1")), Binary(0x21, 0x10, Addresses("198.51.100.7:1")),
        ])
            Assert.Equal((ProxyHeader.Answer.Whole, null, false), Read(header));
    }

    [Fact]
    public void Other_bytes_are_none()
    {
        byte[] addresses = Addresses("198.51.100.7:1");
        foreach (byte[] header in (byte[][])
        [
            Binary(0x11, 0x11, addresses), Binary(0x31, 0x11, addresses), Binary(0x22, 0x11, addresses), Binary(0x21, 0x41, addresses), Binary(0x21, 0x13, addresses),
            Binary(0x21, 0x11, addresses[..11]), Binary(0x21, 0x21, addresses), Binary(0x21, 0x31, new byte[215]), Binary(0x21, 0x11, new byte[ProxyHeader.Most]),
            [.. s_signature[..11], (byte)'\r', 0x21, 0x11, 0, 12, .. addresses],
        ])
            Assert.Equal(ProxyHeader.Answer.Wrong, Read(header).Answer);
        Assert.Equal(ProxyHeader.Answer.Wrong, Read(Binary(0x21, 0x11, new byte[ProxyHeader.Most])[..16]).Answer); // before the rest of it has come
    }

    /// <summary>What a proxy adds: whether TLS ended there is the one thing that is of use here.</summary>
    [Fact]
    public void A_proxy_says_whether_its_client_came_over_TLS()
    {
        byte[] addresses = Addresses("198.51.100.7:1"), name = More(0x02, "example.org"u8.ToArray()), version = More(0x21, "TLSv1.3"u8.ToArray());
        foreach ((byte[] rest, bool isTls) in ((byte[], bool)[])
        [
            (More(0x20, [1, 0, 0, 0, 0, .. version]), true),
            ([.. name, .. More(0x04), .. More(0x20, 3, 0, 0, 0, 0)], true),
            ([.. name, .. More(0xEA, new byte[5000]), .. More(0x20, 1, 0, 0, 0, 0), .. name], true),
            (More(0x20, 0, 0, 0, 0, 1), false),
            (More(0x20), false),
            (name, false),
            ([.. More(0x01, More(0x20, 1, 0, 0, 0, 0))], false), // within another
            ([0x02, 0xFF, 0xFF, .. More(0x20, 1, 0, 0, 0, 0)], false), // longer than there is
            ([1], false),
        ])
            Assert.Equal((ProxyHeader.Answer.Whole, "198.51.100.7:1", isTls), Read(Binary(0x21, 0x11, [.. addresses, .. rest])));
    }
}
