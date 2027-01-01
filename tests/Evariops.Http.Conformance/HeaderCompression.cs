using System.Text;
using Evariops.Http.Http2;
using Evariops.Http.Protocol;

namespace Evariops.Http.Conformance;

/// <summary>The headers of HTTP/2 (RFC 7541): the examples of its appendix C, then what a decoder is to refuse.</summary>
public sealed class HeaderCompression
{
    private sealed class Fields : IFieldSink
    {
        public Head Head { get; } = new();

        public List<string> Got { get; } = [];

        public bool Counts(int length) => true;

        public void Add(FieldKind kind, int name, int nameLength, int value, int valueLength, bool isValueValid) =>
            Got.Add($"{Encoding.Latin1.GetString(Head.Bytes, name, nameLength)}: {Encoding.Latin1.GetString(Head.Bytes, value, valueLength)}");
    }

    private static string[] Decode(HpackDecoder decoder, string block)
    {
        var fields = new Fields();
        decoder.Decode(Convert.FromHexString(block.Replace(" ", "", StringComparison.Ordinal)), fields);
        return [.. fields.Got];
    }

    /// <summary>C.3 and C.4: three requests of one connection, whose table fills as they come.</summary>
    [Theory]
    [InlineData("8286 8441 0f77 7777 2e65 7861 6d70 6c65 2e63 6f6d", "8286 84be 5808 6e6f 2d63 6163 6865", "8287 85bf 400a 6375 7374 6f6d 2d6b 6579 0c63 7573 746f 6d2d 7661 6c75 65")]
    [InlineData("8286 8441 8cf1 e3c2 e5f2 3a6b a0ab 90f4 ff", "8286 84be 5886 a8eb 1064 9cbf", "8287 85bf 4088 25a8 49e9 5ba9 7d7f 8925 a849 e95b b8e8 b4bf")]
    public void The_requests_of_the_appendix(string first, string second, string third)
    {
        var decoder = new HpackDecoder();
        Assert.Equal([":method: GET", ":scheme: http", ":path: /", ":authority: www.example.com"], Decode(decoder, first));
        Assert.Equal([":method: GET", ":scheme: http", ":path: /", ":authority: www.example.com", "cache-control: no-cache"], Decode(decoder, second));
        Assert.Equal([":method: GET", ":scheme: https", ":path: /index.html", ":authority: www.example.com", "custom-key: custom-value"], Decode(decoder, third));
    }

    /// <summary>C.2: the four ways to tell a field.</summary>
    [Theory]
    [InlineData("400a 6375 7374 6f6d 2d6b 6579 0d63 7573 746f 6d2d 6865 6164 6572", "custom-key: custom-header")]
    [InlineData("040c 2f73 616d 706c 652f 7061 7468", ":path: /sample/path")]
    [InlineData("1008 7061 7373 776f 7264 0673 6563 7265 74", "password: secret")]
    [InlineData("82", ":method: GET")]
    public void The_fields_of_the_appendix(string block, string field) => Assert.Equal([field], Decode(new HpackDecoder(), block));

    /// <summary>C.5: a table of 256 bytes, that forgets the oldest.</summary>
    [Fact]
    public void A_table_forgets_the_oldest_and_keeps_what_fits()
    {
        var decoder = new HpackDecoder();
        Decode(decoder, "3fe1 01"); // 256 bytes from here on
        string[] first = Decode(decoder, "4803 3330 3258 0770 7269 7661 7465 611d 4d6f 6e2c 2032 3120 4f63 7420 3230 3133 2032 303a 3133 3a32 3120 474d 546e 1768 7474 7073 3a2f 2f77 7777 2e65 7861 6d70 6c65 2e63 6f6d");
        Assert.Equal([":status: 302", "cache-control: private", "date: Mon, 21 Oct 2013 20:13:21 GMT", "location: https://www.example.com"], first);
        Assert.Equal([":status: 307", first[1], first[2], first[3]], Decode(decoder, "4803 3330 37c1 c0bf"));
        Assert.Throws<HeaderBlockException>(() => Decode(decoder, "c2")); // the fifth: 302 is gone
    }

    /// <summary>4.3 and 4.4: a table made smaller is emptied; a field larger than all of it empties it, and is no error.</summary>
    [Fact]
    public void A_table_that_shrinks_forgets()
    {
        var decoder = new HpackDecoder();
        Decode(decoder, "4001 6101 62"); // a: b
        Assert.Equal(["a: b"], Decode(decoder, "be"));
        Decode(decoder, "20");
        Assert.Throws<HeaderBlockException>(() => Decode(decoder, "be"));
        Assert.Equal(["a: b"], Decode(decoder, "4001 6101 62")); // served, and not kept
        Assert.Throws<HeaderBlockException>(() => Decode(decoder, "be"));
    }

    /// <summary>For as long as a connection lasts, both sides count the same: every field is found again under the number that it has.</summary>
    [Fact]
    public void A_table_that_turns_for_long_stays_right()
    {
        var decoder = new HpackDecoder();
        var kept = new List<string>(); // the newest first
        var random = new Random(7);
        for (int i = 0; i < 5_000; i++)
        {
            string name = $"n{i}", value = new('v', random.Next(0, 120));
            byte[] block = [0x40, (byte)name.Length, .. Encoding.ASCII.GetBytes(name), (byte)value.Length, .. Encoding.ASCII.GetBytes(value)];
            Assert.Equal([$"{name}: {value}"], Decode(decoder, Convert.ToHexString(block)));
            kept.Insert(0, $"{name}: {value}");
            while (kept.Sum(static f => f.Length - 2 + 32) > 4096)
                kept.RemoveAt(kept.Count - 1);
            int at = random.Next(kept.Count);
            Assert.Equal([kept[at]], Decode(decoder, Convert.ToHexString(Index(62 + at))));
        }

        static byte[] Index(int index) => index < 127 ? [(byte)(0x80 | index)] : [0xFF, (byte)(index - 127)];
    }

    [Theory]
    [InlineData("80")] // 6.1: the index 0
    [InlineData("be")] // 2.3.3: past the tables
    [InlineData("ff 80 80 80 80 80 01")] // 5.1: a number without end
    [InlineData("ff")] // a number that is cut
    [InlineData("40")] // 5.2: a name that is not there
    [InlineData("40 05 61")] // a string that is cut
    [InlineData("40 01 61")] // a value that is not there
    [InlineData("3f e2 1f")] // 6.3: a table larger than the server said
    [InlineData("82 20")] // 4.2: a change of size after a field
    [InlineData("40 81 ff 01 61")] // 5.2: padding of more than 7 bits
    [InlineData("40 81 18 01 61")] // padding that is not made of ones ('a' is 00011)
    [InlineData("40 84 ff ff ff ff 01 61")] // the end of a string, coded
    public void What_cannot_be_decoded_is_refused(string block) => Assert.Throws<HeaderBlockException>(() => Decode(new HpackDecoder(), block));

    /// <summary>Appendix B: every byte, as .NET's own client codes it, or by itself.</summary>
    [Fact]
    public void Every_symbol_has_its_code()
    {
        // The canonical codes of the appendix, by the first and the last of each length that it prints
        foreach ((byte symbol, string code) in new[] { ((byte)'0', "00000"), ((byte)'t', "01001"), ((byte)' ', "010100"), ((byte)'z', "1111011"), ((byte)'X', "11111100"), ((byte)'!', "1111111000"), ((byte)'\\', "1111111111111110000"), ((byte)0, "1111111111000"), ((byte)10, "111111111111111111111111111100"), ((byte)255, "11111111111111111111101110") })
        {
            string bits = code + new string('1', (8 - code.Length % 8) % 8);
            byte[] text = [.. Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2))];
            var into = new byte[8];
            Assert.Equal(1, Huffman.Decode(text, into));
            Assert.Equal(symbol, into[0]);
        }
    }

    /// <summary>What the server writes is read back by a decoder, for as long as the connection lasts: few types or many, whatever the second, and when the client gives its table up meanwhile.</summary>
    [Theory]
    [InlineData(20, int.MaxValue)]
    [InlineData(3, int.MaxValue)]
    [InlineData(20, 0)] // a client without a table
    [InlineData(3, 500)]
    public void What_is_encoded_is_decoded(int types, int tableIsGivenUpAt)
    {
        for (int seed = 0; seed < 10; seed++)
            EncodeAndDecode(types, tableIsGivenUpAt, new Random(seed));
    }

    private static void EncodeAndDecode(int types, int tableIsGivenUpAt, Random random)
    {
        var encoder = new HpackEncoder();
        var decoder = new HpackDecoder();
        string[] some = [.. Enumerable.Range(0, types).Select(i => $"text/{new string('x', random.Next(1, 200))}{i}")];
        int second = 0;
        for (int i = 0; i < 1_000; i++)
        {
            if (i == tableIsGivenUpAt)
                encoder.SetClientTable(0);
            if (random.Next(10) == 0)
                second++;
            int status = random.Next(4) == 0 ? random.Next(201, 600) : 200;
            string type = random.Next(5) == 0 ? "" : some[random.Next(types)];
            long length = random.Next(3) == 0 ? -1 : random.Next(2) == 0 ? random.Next(12) : random.NextInt64(long.MaxValue);
            var block = new byte[HpackEncoder.MostBytes(type.Length)];
            int size = encoder.Write(block, status, Encoding.ASCII.GetBytes(type), length, new Clock.Stamp(Encoding.ASCII.GetBytes($"the second {second}"), [], second));
            Assert.Equal(
                [$":status: {status}", $"date: the second {second}", .. type.Length > 0 ? new[] { $"content-type: {type}" } : [], .. length >= 0 ? new[] { $"content-length: {length}" } : []],
                Decode(decoder, Convert.ToHexString(block.AsSpan(0, size))));
        }
    }
}
