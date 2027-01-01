using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Http.Protocol;

/// <summary>
/// The bytes of a head of HTTP/1.1, looked at once, 64 at a time: where the next byte is that no name may have, and the next that no value may. That is where each of them ends, and whether it is valid: no byte of a head
/// is looked at again for the other question, nor for the next field.
/// </summary>
/// <param name="bytes">The head, and <see cref="Behind"/> bytes more, whatever they are.</param>
internal ref struct HeadScan(ReadOnlySpan<byte> bytes)
{
    /// <summary>The bytes that are read at once, and so behind the head too.</summary>
    public const int Behind = 64;

    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _from = -Behind;
    private ulong _notOfNames, _notOfValues; // of the 64 from there on, a bit for each

    /// <summary>Whether this processor does it. One that does not is better off without.</summary>
    public static bool IsSupported => Vector128.IsHardwareAccelerated;

    /// <summary>The first byte from <paramref name="at"/> on that is none of a token. There is one: a head ends by a line that is empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EndOfName(int at)
    {
        ulong rest = (uint)(at - _from) < 64 ? _notOfNames >> (at - _from) : 0;
        return rest != 0 ? at + BitOperations.TrailingZeroCount(rest) : Further(at, isName: true);
    }

    /// <summary>The same of a byte that is none of a value: a space and a tab are some, and what is beyond ASCII is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EndOfValue(int at)
    {
        ulong rest = (uint)(at - _from) < 64 ? _notOfValues >> (at - _from) : 0;
        return rest != 0 ? at + BitOperations.TrailingZeroCount(rest) : Further(at, isName: false);
    }

    private int Further(int at, bool isName)
    {
        if ((uint)(at - _from) < 64)
            at = _from + 64; // there is none in what was read
        while (true)
        {
            Read(at);
            ulong found = isName ? _notOfNames : _notOfValues;
            if (found != 0)
                return at + BitOperations.TrailingZeroCount(found);
            at += 64;
        }
    }

    private void Read(int at)
    {
        _from = at;
        ReadOnlySpan<byte> some = _bytes.Slice(at, 64);
        if (Avx512BW.IsSupported)
        {
            Vector512<byte> all = Vector512.Create(some);
            Vector512<byte> low = Avx512BW.Shuffle(Vector512.Create(TokenByLowHalf), all); // nothing, beyond ASCII
            Vector512<byte> high = Avx512BW.Shuffle(Vector512.Create(BitOfHighHalf), (all >>> 4) & Vector512.Create((byte)0x0F));
            _notOfNames = Vector512.Equals(low & high, Vector512<byte>.Zero).ExtractMostSignificantBits();
            _notOfValues = (Vector512.LessThan(all, Vector512.Create((byte)' ')).ExtractMostSignificantBits() & ~Vector512.Equals(all, Vector512.Create((byte)'\t')).ExtractMostSignificantBits())
                | Vector512.Equals(all, Vector512.Create((byte)0x7F)).ExtractMostSignificantBits();
        }
        else if (Avx2.IsSupported)
        {
            _notOfNames = Names(Vector256.Create(some)) | (ulong)Names(Vector256.Create(some[32..])) << 32;
            _notOfValues = Values(Vector256.Create(some)) | (ulong)Values(Vector256.Create(some[32..])) << 32;
        }
        else
        {
            _notOfNames = _notOfValues = 0;
            for (int i = 0; i < 64; i += 16)
            {
                Vector128<byte> all = Vector128.Create(some[i..]);
                _notOfNames |= (ulong)Names(all) << i;
                _notOfValues |= (ulong)Values(all) << i;
            }
        }
    }

    private static uint Names(Vector256<byte> all)
    {
        Vector256<byte> low = Avx2.Shuffle(Vector256.Create(TokenByLowHalf), all), high = Avx2.Shuffle(Vector256.Create(BitOfHighHalf), (all >>> 4) & Vector256.Create((byte)0x0F));
        return Vector256.Equals(low & high, Vector256<byte>.Zero).ExtractMostSignificantBits();
    }

    private static uint Values(Vector256<byte> all) =>
        (Vector256.LessThan(all, Vector256.Create((byte)' ')) & ~Vector256.Equals(all, Vector256.Create((byte)'\t')) | Vector256.Equals(all, Vector256.Create((byte)0x7F))).ExtractMostSignificantBits();

    private static uint Names(Vector128<byte> all) => Vector128.Equals(OfSet(Vector128.Create(TokenByLowHalf), all), Vector128<byte>.Zero).ExtractMostSignificantBits();

    private static uint Values(Vector128<byte> all) =>
        (Vector128.LessThan(all, Vector128.Create((byte)' ')) & ~Vector128.Equals(all, Vector128.Create((byte)'\t')) | Vector128.Equals(all, Vector128.Create((byte)0x7F))).ExtractMostSignificantBits();

    /// <summary>For each byte, 0 if the set has it not: it is told by the low half of each, with a bit for each high half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> OfSet(Vector128<byte> byLowHalf, Vector128<byte> all) =>
        Vector128.ShuffleNative(byLowHalf, all & Vector128.Create((byte)0x0F)) & Vector128.ShuffleNative(Vector128.Create(BitOfHighHalf), all >>> 4);

    // Four times the same sixteen bytes, for the three widths

    private static ReadOnlySpan<byte> TokenByLowHalf =>
    [
        0xE8, 0xFC, 0xF8, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xF8, 0xF8, 0xF4, 0x54, 0xD0, 0x54, 0xF4, 0x70,
        0xE8, 0xFC, 0xF8, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xF8, 0xF8, 0xF4, 0x54, 0xD0, 0x54, 0xF4, 0x70,
        0xE8, 0xFC, 0xF8, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xF8, 0xF8, 0xF4, 0x54, 0xD0, 0x54, 0xF4, 0x70,
        0xE8, 0xFC, 0xF8, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xF8, 0xF8, 0xF4, 0x54, 0xD0, 0x54, 0xF4, 0x70,
    ];

    private static ReadOnlySpan<byte> BitOfHighHalf =>
    [
        1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private static ReadOnlySpan<byte> AuthorityByLowHalf => [0xA8, 0xFC, 0xF8, 0xF8, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0xFC, 0x7C, 0x50, 0x7C, 0xD4, 0x70];

    /// <summary>What a target is, by one look at its bytes and at those behind it.</summary>
    /// <param name="some">64 bytes, from its first on.</param>
    /// <param name="length">Its length: the byte behind it is none that a target may have. 64: it is longer than that.</param>
    /// <param name="path">That of its path, which ends where its query begins.</param>
    /// <param name="isNormal">False: the path may be written otherwise than its normal form (<see cref="UriText.MayNotBeNormal"/>).</param>
    public static void Target(ReadOnlySpan<byte> some, out int length, out int path, out bool isNormal)
    {
        ulong ends, questions, percents, slashes, dots;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<byte> all = Vector512.Create(some);
            ends = Vector512.GreaterThan(all - Vector512.Create((byte)0x21), Vector512.Create((byte)(0x7E - 0x21))).ExtractMostSignificantBits() | Vector512.Equals(all, Vector512.Create((byte)'#')).ExtractMostSignificantBits();
            questions = Vector512.Equals(all, Vector512.Create((byte)'?')).ExtractMostSignificantBits();
            percents = Vector512.Equals(all, Vector512.Create((byte)'%')).ExtractMostSignificantBits();
            slashes = Vector512.Equals(all, Vector512.Create((byte)'/')).ExtractMostSignificantBits();
            dots = Vector512.Equals(all, Vector512.Create((byte)'.')).ExtractMostSignificantBits();
        }
        else
        {
            ends = questions = percents = slashes = dots = 0;
            for (int i = 0; i < 64; i += 16)
            {
                Vector128<byte> all = Vector128.Create(some.Slice(i, 16));
                ends |= (ulong)(Vector128.GreaterThan(all - Vector128.Create((byte)0x21), Vector128.Create((byte)(0x7E - 0x21))) | Vector128.Equals(all, Vector128.Create((byte)'#'))).ExtractMostSignificantBits() << i;
                questions |= (ulong)Vector128.Equals(all, Vector128.Create((byte)'?')).ExtractMostSignificantBits() << i;
                percents |= (ulong)Vector128.Equals(all, Vector128.Create((byte)'%')).ExtractMostSignificantBits() << i;
                slashes |= (ulong)Vector128.Equals(all, Vector128.Create((byte)'/')).ExtractMostSignificantBits() << i;
                dots |= (ulong)Vector128.Equals(all, Vector128.Create((byte)'.')).ExtractMostSignificantBits() << i;
            }
        }

        length = BitOperations.TrailingZeroCount(ends);
        path = Math.Min(length, BitOperations.TrailingZeroCount(questions));
        ulong odd = percents | slashes << 1 & dots;
        isNormal = BitOperations.TrailingZeroCount(odd) >= path;
    }

    /// <summary>The same as <see cref="Grammar.IsAuthority"/> for most: the name of a host or its address, and perhaps a port, of 8 bytes to 32. False: it is one that has to be looked at longer.</summary>
    public static bool IsUsualAuthority(ReadOnlySpan<byte> text)
    {
        if (!Vector128.IsHardwareAccelerated || text.Length is < 8 or > 32 || text[0] == '[')
            return false;
        ulong wrong, colons, others; // than digits
        if (text.Length < 16)
        {
            // Its first eight, and its last eight: some are both
            Look(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(text), BinaryPrimitives.ReadUInt64LittleEndian(text[^8..])).AsByte(), out uint w, out uint c, out uint o);
            int apart = text.Length - 8;
            (wrong, colons, others) = (w, (c & 0xFF) | (ulong)(c >> 8) << apart, (o & 0xFF) | (ulong)(o >> 8) << apart);
        }
        else
        {
            Look(Vector128.Create(text), out uint w, out uint c, out uint o);
            Look(Vector128.Create(text[^16..]), out uint lastWrong, out uint lastColons, out uint lastOthers);
            int apart = text.Length - 16;
            (wrong, colons, others) = (w | lastWrong, c | (ulong)lastColons << apart, o | (ulong)lastOthers << apart);
        }

        // Behind the first colon there are digits alone
        return wrong == 0 && (colons == 0 || others >> BitOperations.TrailingZeroCount(colons) == 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Look(Vector128<byte> all, out uint wrong, out uint colons, out uint others)
    {
        wrong = Vector128.Equals(OfSet(Vector128.Create(AuthorityByLowHalf), all), Vector128<byte>.Zero).ExtractMostSignificantBits();
        colons = Vector128.Equals(all, Vector128.Create((byte)':')).ExtractMostSignificantBits();
        others = Vector128.GreaterThan(all - Vector128.Create((byte)'0'), Vector128.Create((byte)9)).ExtractMostSignificantBits();
    }
}
