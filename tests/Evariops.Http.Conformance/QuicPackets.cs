using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;

namespace Evariops.Http.Conformance;

/// <summary>What RFC 9000 wants of the packets of a client (17), and RFC 9001 of how they are protected (5): what is no packet is dropped, and what is one, and wrong, ends the connection.</summary>
public sealed class QuicPackets : IDisposable
{
    private const int IdLength = 8;

    private static readonly byte[] s_server = [1, 2, 3, 4, 5, 6, 7, 8], s_client = [9, 8, 7];

    private readonly PacketKeys _client = PacketKeys.OfInitial(TlsCryptography.OfSystem, s_server, isServer: false), _serverKeys = PacketKeys.OfInitial(UnderTest.Cryptography, s_server);

    public void Dispose()
    {
        _client.Dispose();
        _serverKeys.Dispose();
    }

    // ---- Headers ------------------------------------------------------------------------------------------------

    private static byte[] Id(byte[] id) => [(byte)id.Length, .. id];

    /// <summary>A long header, and what is behind it.</summary>
    private static byte[] Long(byte first, uint version, byte[] destination, byte[] source, params byte[] rest)
    {
        var number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, version);
        return [first, .. number, .. Id(destination), .. Id(source), .. rest];
    }

    private static readonly byte[] s_payload = new byte[30];

    private static readonly Dictionary<string, byte[]> s_none = new()
    {
        ["nothing"] = [],
        ["17.2: a long header without its fixed bit"] = Long(0x80, 1, s_server, s_client, [0, 30, .. s_payload]),
        ["17.3.1: a short header without its fixed bit"] = [0x00, .. s_server, .. s_payload],
        ["17.3.1: a short header that is cut"] = [0x40, 1, 2, 3],
        ["17.2: a version that is cut"] = [0xC0, 0, 0, 0],
        ["17.2: no names"] = [0xC0, 0, 0, 0, 1],
        ["17.2: a name that is cut"] = [0xC0, 0, 0, 0, 1, 8, 1, 2, 3],
        ["17.2: no name of the client"] = [0xC0, 0, 0, 0, 1, .. Id(s_server)],
        ["17.2: a name of the client that is cut"] = [0xC0, 0, 0, 0, 1, .. Id(s_server), 5, 1],
        ["17.2: a name of the server that is too long"] = Long(0xC0, 1, new byte[21], s_client, [0, 30, .. s_payload]),
        ["17.2: a name of the client that is too long"] = Long(0xC0, 1, s_server, new byte[21], [0, 30, .. s_payload]),
        ["17.2.1: the versions, that are the server's to tell"] = Long(0xC0, 0, s_server, s_client, 0, 0, 0, 1),
        ["17.2.5: a demand to try again, that is the server's too"] = Long(0xF0, 1, s_server, s_client, s_payload),
        ["17.2.2: no token"] = Long(0xC0, 1, s_server, s_client),
        ["17.2.2: a token that is cut"] = Long(0xC0, 1, s_server, s_client, 5, 1, 2),
        ["17.2.2: a token of more bytes than there can be"] = Long(0xC0, 1, s_server, s_client, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. s_payload]),
        ["17.2: no length"] = Long(0xC0, 1, s_server, s_client, 0),
        ["17.2: a length that is cut"] = Long(0xE0, 1, s_server, s_client, 0x40),
        ["17.2: a length of more than there is"] = Long(0xE0, 1, s_server, s_client, [31, .. s_payload]),
    };

    public static TheoryData<string> None => [.. s_none.Keys];

    [Theory]
    [MemberData(nameof(None))]
    public void What_is_no_packet_is_known_by_its_header(string what)
    {
        Assert.False(PacketHeader.TryRead(s_none[what], IdLength, out PacketHeader header));
        Assert.Equal(0, header.Length);
    }

    /// <summary>Whatever comes, and however it is cut: it is read or not, within its bounds.</summary>
    [Fact]
    public void Any_bytes_are_a_header_or_none()
    {
        var random = new Random(1);
        int read = 0;
        for (int i = 0; i < 200_000; i++)
        {
            var bytes = new byte[random.Next(80)];
            random.NextBytes(bytes);
            if (bytes.Length > 6 && i % 2 == 0)
                (bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5]) = ((byte)(bytes[0] | 0xC0), 0, 0, 0, 1, (byte)(bytes[5] & 7));
            if (!PacketHeader.TryRead(bytes, IdLength, out PacketHeader header))
                continue;
            read++;
            Assert.InRange(header.Length, 1, bytes.Length);
            Assert.InRange(header.NumberAt, 0, header.Length);
        }

        Assert.InRange(read, 10_000, 199_999);
    }

    /// <summary>RFC 8999 and 17.2.1: of another version, nothing is known but the two names, of any length: the client is told which versions there are.</summary>
    [Theory]
    [InlineData(8, 3)]
    [InlineData(255, 255)]
    [InlineData(0, 0)]
    public void A_client_of_another_version_is_told_of_this_one(int destinationLength, int sourceLength)
    {
        byte[] destination = RandomNumberGenerator.GetBytes(destinationLength), source = RandomNumberGenerator.GetBytes(sourceLength);
        Assert.True(PacketHeader.TryRead(Long(0x80, 0x6B3343CF, destination, source, 1, 2, 3), IdLength, out PacketHeader header));
        Assert.Equal((PacketKind.OtherVersion, 0x6B3343CFu), (header.Kind, header.Version));
        var answer = new byte[600];
        answer = answer[..OtherPackets.WriteVersions(answer, header)];
        Assert.Equal(Long(0xC0, 0, source, destination), answer[..^8]);
        Assert.Equal(0x0A0A0A0Au, BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(answer.Length - 8)) & 0x0F0F0F0F); // 6.3: one that is no version
        Assert.Equal([0, 0, 0, 1], answer[^4..]);
    }

    // ---- What is protected ----------------------------------------------------------------------------------------

    /// <summary>A packet of the client as it leaves, with what is hidden as a test wants it.</summary>
    private byte[] Initial(byte[] payload, long number = 0, byte bits = 0, byte[]? token = null)
    {
        const int NumberLength = 4;
        var packet = new byte[1500];
        int numberAt = PacketHeader.WriteLong(packet, PacketKind.Initial, s_server, s_client, NumberLength);
        if (token is not null)
        {
            int at = numberAt - 3;
            packet[at] = (byte)token.Length;
            token.CopyTo(packet, at + 1);
            numberAt += token.Length;
        }

        packet[0] |= bits;
        payload.CopyTo(packet, numberAt + NumberLength);
        packet = packet[..(numberAt + NumberLength + payload.Length + PayloadKey.Tag)];
        _client.Seal(packet, numberAt, NumberLength, number);
        return packet;
    }

    /// <summary>What the packets of a datagram hold, and "-" for each that does not open.</summary>
    private List<string> Open(byte[] datagram)
    {
        var held = new List<string>();
        for (Span<byte> rest = datagram; PacketHeader.TryRead(rest, IdLength, out PacketHeader header); rest = rest[header.Length..])
        {
            held.Add(header.Kind == PacketKind.Initial && _serverKeys.TryOpen(rest[..header.Length], header.NumberAt, PacketNumber.None, out _, out ReadOnlySpan<byte> payload)
                ? Convert.ToHexString(payload.TrimEnd((byte)0)) : "-");
        }

        return held;
    }

    [Fact]
    public void A_token_comes_back_with_the_hello()
    {
        byte[] packet = Initial([1, 2, 3], token: [5, 6, 7]);
        Assert.True(PacketHeader.TryRead(packet, IdLength, out PacketHeader header));
        Assert.Equal([5, 6, 7], header.Token.ToArray());
        Assert.Equal(["010203"], Open(packet));
    }

    /// <summary>12.2: each packet of a datagram counts by itself, whatever became of the others.</summary>
    [Fact]
    public void Packets_follow_each_other_in_a_datagram()
    {
        byte[] one = Initial([1]), other = Initial([2], number: 1), damaged = Initial([3], number: 2);
        damaged[^1] ^= 1;
        byte[] handshake = Long(0xE0, 1, s_server, s_client, [30, .. s_payload]), early = Long(0xD0, 1, s_server, s_client, [30, .. s_payload]);
        Assert.Equal(["01", "-", "-", "-", "02"], Open([.. one, .. damaged, .. early, .. handshake, .. other]));
        Assert.Equal(["01", "-"], Open([.. one, 0x40, .. s_server, .. s_payload])); // one with a short header is the last
        Assert.Equal(["01"], Open([.. one, 0, 0, 0, 0]));
    }

    /// <summary>5.4.2: a number and what it is hidden by, or there is no packet.</summary>
    [Fact]
    public void A_packet_that_is_too_short_does_not_open()
    {
        for (int length = 0; length < 40; length++)
            Assert.Equal(["-"], Open(Long(0xC0, 1, s_server, s_client, [0, (byte)length, .. new byte[length]])));
    }

    /// <summary>5.3: all of it is protected, down to what everybody can read. And a packet that is not the client's is no error of the client's.</summary>
    [Fact]
    public void A_packet_that_is_changed_does_not_open()
    {
        byte[] packet = Initial([1, 2, 3], token: [5]);
        for (int at = 0; at < packet.Length; at++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                var changed = (byte[])packet.Clone();
                changed[at] ^= (byte)(1 << bit);
                Assert.DoesNotContain("010203", Open(changed));
            }
        }

        Assert.Equal(["010203"], Open(packet));
    }

    /// <summary>17.2: bits that have no meaning are 0, and it is only said of a packet that was opened: who made one up is told nothing.</summary>
    [Theory]
    [InlineData(0x04)]
    [InlineData(0x08)]
    public void Bits_without_a_meaning_end_the_connection(byte bit)
    {
        byte[] packet = Initial([1], bits: bit), changed = (byte[])packet.Clone();
        changed[^1] ^= 1;
        Assert.Equal(["-"], Open(changed));
        Assert.Equal(QuicError.ProtocolViolation, Assert.Throws<QuicException>(() => Open(packet)).Error);
    }

    /// <summary>17.3.1: the same of an open connection.</summary>
    [Theory]
    [InlineData(0x08)]
    [InlineData(0x10)]
    public void Bits_without_a_meaning_end_an_open_connection(byte bit)
    {
        byte[] one = RandomNumberGenerator.GetBytes(48), other = RandomNumberGenerator.GetBytes(48);
        using ApplicationKeys client = new(TlsCryptography.OfSystem, one, other), server = new(UnderTest.Cryptography, other, one);
        var packet = new byte[1 + IdLength + 1 + 10 + PayloadKey.Tag];
        int numberAt = PacketHeader.WriteShort(packet, s_server, spins: false, numberLength: 1);
        packet[0] |= bit;
        client.Seal(packet, numberAt, 1, 0);
        byte[] changed = (byte[])packet.Clone();
        changed[^1] ^= 1;
        Assert.False(server.TryOpen(changed, numberAt, PacketNumber.None, out _, out _));
        Assert.Equal(QuicError.ProtocolViolation, Assert.Throws<QuicException>(() => server.TryOpen(packet, numberAt, PacketNumber.None, out _, out _)).Error);
    }

    // ---- What has no connection -------------------------------------------------------------------------------------

    /// <summary>10.3: it looks like any packet, ends with what only the client knows, and is shorter than what it answers.</summary>
    [Theory]
    [InlineData(1200, 42)]
    [InlineData(43, 42)]
    [InlineData(42, 41)]
    [InlineData(22, 21)]
    [InlineData(21, 0)]
    [InlineData(1, 0)]
    public void A_connection_that_was_forgotten_is_over(int received, int expected)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32), token = new byte[OtherPackets.ResetTokenLength], packet = new byte[100];
        OtherPackets.WriteResetToken(token, key, s_server);
        int length = OtherPackets.WriteReset(packet, received, token);
        Assert.Equal(expected, length);
        if (length == 0)
            return;
        Assert.Equal(0x40, packet[0] & 0xC0);
        Assert.Equal(token, packet[(length - token.Length)..length]);
        byte[] again = new byte[token.Length], another = new byte[token.Length];
        OtherPackets.WriteResetToken(again, key, s_server);
        OtherPackets.WriteResetToken(another, key, s_client);
        Assert.Equal(token, again);
        Assert.NotEqual(token, another);
    }
}
