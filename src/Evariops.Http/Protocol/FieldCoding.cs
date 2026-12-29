namespace Evariops.Http.Protocol;

/// <summary>The integers and strings that HPACK and QPACK are told with (RFC 7541, 5; RFC 9204, 4.1).</summary>
internal static class FieldCoding
{
    /// <summary>What follows an integer that its first byte has no room for: <paramref name="value"/> is all that it could say.</summary>
    public static int ReadRest(ReadOnlySpan<byte> block, ref int i, int value)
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

    /// <summary>
    /// A string, written to the head at <paramref name="at"/>, which is not moved forward. The bits of <paramref name="mask"/> in its first byte are of
    /// its length, and the one above them tells whether it is coded.
    /// </summary>
    public static int ReadString(ReadOnlySpan<byte> block, ref int i, Head head, int at, int mask = 0x7F)
    {
        if (i >= block.Length)
            throw new HeaderBlockException("A string is missing.");
        bool isHuffman = (block[i] & (mask + 1)) != 0;
        int length = block[i++] & mask;
        if (length == mask)
            length = ReadRest(block, ref i, mask);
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
}
