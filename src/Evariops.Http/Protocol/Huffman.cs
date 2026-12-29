namespace Evariops.Http.Protocol;

/// <summary>The code of RFC 7541, appendix B. It is canonical: the lengths of its codes are enough to make it.</summary>
internal static class Huffman
{
    private static ReadOnlySpan<byte> Lengths =>
    [
        13, 23, 28, 28, 28, 28, 28, 28, 28, 24, 30, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 28,
        6, 10, 10, 12, 13, 6, 8, 11, 10, 10, 8, 11, 8, 6, 6, 6, 5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 7, 8, 15, 6, 12, 10,
        13, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 8, 7, 8, 13, 19, 13, 14, 6,
        15, 5, 6, 5, 6, 5, 6, 6, 6, 5, 7, 7, 6, 6, 6, 5, 6, 7, 6, 5, 5, 6, 7, 7, 7, 7, 7, 15, 11, 14, 13, 28,
        20, 22, 20, 20, 22, 22, 22, 23, 22, 23, 23, 23, 23, 23, 24, 23, 24, 24, 22, 23, 24, 23, 23, 23, 23, 21, 22, 23, 22, 23, 23, 24,
        22, 21, 20, 22, 22, 23, 23, 21, 23, 22, 22, 24, 21, 22, 23, 23, 21, 21, 22, 21, 23, 22, 23, 23, 20, 22, 22, 22, 23, 22, 22, 23,
        26, 26, 20, 19, 22, 23, 22, 25, 26, 26, 26, 27, 27, 26, 24, 25, 19, 21, 26, 27, 27, 26, 27, 24, 21, 21, 26, 26, 28, 27, 27, 27,
        20, 24, 20, 21, 22, 21, 21, 23, 22, 22, 25, 25, 24, 24, 26, 23, 26, 27, 26, 26, 27, 27, 27, 27, 27, 28, 27, 27, 27, 27, 27, 26,
        30,
    ];

    private const int EndOfString = 256;

    // A walk of the tree, 4 bits at a time: for a node and 4 bits, the next node, and the symbol that ended on the way
    private struct Step
    {
        public short Node;
        public short Symbol; // -1: none; -2: not a code
    }

    private static readonly Step[] s_steps;
    private static readonly bool[] s_mayEnd; // whether a string may end in this node: only bits set to 1 since its last symbol, 7 at most

    static Huffman()
    {
        var children = new List<int[]> { new[] { -1, -1 } }; // a node, or ~symbol - 1
        uint code = 0;
        int last = 0;
        foreach (int symbol in Enumerable.Range(0, 257).OrderBy(s => Lengths[s]).ThenBy(s => s))
        {
            int length = Lengths[symbol];
            code <<= length - last;
            last = length;
            int node = 0;
            for (int bit = length - 1; bit > 0; bit--)
            {
                int side = (int)(code >> bit) & 1;
                if (children[node][side] == -1)
                {
                    children[node][side] = children.Count;
                    children.Add([-1, -1]);
                }

                node = children[node][side];
            }

            children[node][code & 1] = -2 - symbol;
            code++;
        }

        s_steps = new Step[children.Count * 16];
        for (int node = 0; node < children.Count; node++)
        {
            for (int bits = 0; bits < 16; bits++)
            {
                int at = node, symbol = -1;
                for (int bit = 3; bit >= 0 && symbol != -2; bit--)
                {
                    int next = children[at][(bits >> bit) & 1];
                    if (next >= 0)
                    {
                        at = next;
                    }
                    else if (next == -2 - EndOfString || next == -1)
                    {
                        symbol = -2; // the end of a string is never sent
                    }
                    else
                    {
                        symbol = -2 - next; // at most one in 4 bits, the shortest code has 5
                        at = 0;
                    }
                }

                s_steps[node * 16 + bits] = new Step { Node = (short)at, Symbol = (short)symbol };
            }
        }

        s_mayEnd = new bool[children.Count];
        for (int depth = 0, node = 0; depth <= 7 && node >= 0; depth++)
        {
            s_mayEnd[node] = true;
            node = children[node][1];
        }
    }

    public static int Decode(ReadOnlySpan<byte> text, Span<byte> into)
    {
        int node = 0, length = 0;
        Step[] steps = s_steps;
        foreach (byte b in text)
        {
            for (int half = 4; half >= 0; half -= 4)
            {
                Step step = steps[node * 16 + ((b >> half) & 0xF)];
                if (step.Symbol >= 0)
                    into[length++] = (byte)step.Symbol;
                else if (step.Symbol == -2)
                    throw new HeaderBlockException("A string is not coded as it should.");
                node = step.Node;
            }
        }

        return s_mayEnd[node] ? length : throw new HeaderBlockException("A string ends in the middle of a symbol.");
    }
}
