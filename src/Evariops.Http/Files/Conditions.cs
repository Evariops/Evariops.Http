using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>What a client asks of a file besides its name: only if it has changed, only if it has not, or only a part of it (RFC 9110, 13 and 14).</summary>
internal static class Conditions
{
    /// <summary>What the client is to get.</summary>
    internal enum Answer
    {
        /// <summary>The file, by a 200.</summary>
        Whole,

        /// <summary>The part that it asked for, by a 206.</summary>
        Part,

        /// <summary>Nothing: it has that version already, a 304.</summary>
        NotModified,

        /// <summary>Nothing: this is not the version that it wants, a 412.</summary>
        Failed,

        /// <summary>Nothing: the file ends before the part that it asked for, a 416.</summary>
        NoSuchPart,
    }

    /// <summary>What is in the place of a field that came twice and may not: it means nothing, and the field goes for nothing.</summary>
    private static ReadOnlySpan<byte> Wrong => "?"u8;

    /// <summary>Looks at what the request says. The conditions come in the order of RFC 9110, 13.2.2.</summary>
    /// <param name="exchange">The request.</param>
    /// <param name="file">The version that there is.</param>
    /// <param name="length">The length of the file.</param>
    /// <param name="from">Where what is sent of it begins.</param>
    /// <param name="count">How much is sent of it.</param>
    public static Answer Judge(ExchangeCore exchange, in Validators file, long length, out long from, out long count)
    {
        (from, count) = (0, length);
        if (exchange.Verb is not (Verb.Get or Verb.Head))
            return Answer.Whole;
        bool wantsOne = false, isWanted = false, hasSome = false, isHad = false;
        ReadOnlySpan<byte> unmodifiedSince = default, modifiedSince = default, range = default, ifRange = default;
        Head head = exchange.Fields;
        foreach (ref readonly Head.Field field in head.Fields.AsSpan(0, head.Count)) // once over them: most requests have none of these
        {
            switch (field.NameLength)
            {
                case 5 when Is(head, field, "range"u8):
                    Take(ref range, head.ValueOf(field));
                    break;
                case 8 when Is(head, field, "if-range"u8):
                    Take(ref ifRange, head.ValueOf(field));
                    break;
                case 8 when Is(head, field, "if-match"u8):
                    wantsOne = true;
                    isWanted |= Has(head.ValueOf(field), file.Tag, isWeakEnough: false);
                    break;
                case 13 when Is(head, field, "if-none-match"u8):
                    hasSome = true;
                    isHad |= Has(head.ValueOf(field), file.Tag, isWeakEnough: true);
                    break;
                case 17 when Is(head, field, "if-modified-since"u8):
                    Take(ref modifiedSince, head.ValueOf(field));
                    break;
                case 19 when Is(head, field, "if-unmodified-since"u8):
                    Take(ref unmodifiedSince, head.ValueOf(field));
                    break;
            }
        }

        if (wantsOne ? !isWanted : !unmodifiedSince.IsEmpty && HttpDate.TryRead(unmodifiedSince, out long then) && file.Modified > then)
            return Answer.Failed;
        if (hasSome ? isHad : !modifiedSince.IsEmpty && !file.Date.IsEmpty && HttpDate.TryRead(modifiedSince, out then) && file.Modified <= then)
            return Answer.NotModified;
        if (range.IsEmpty || exchange.Verb != Verb.Get)
            return Answer.Whole;
        if (!ifRange.IsEmpty && !ifRange.SequenceEqual(file.Tag) && !ifRange.SequenceEqual(file.Date))
            return Answer.Whole; // what it has is the beginning of another version
        return Find(range, length, out from, out count);
    }

    private static bool Is(Head head, in Head.Field field, ReadOnlySpan<byte> name) => Ascii.EqualsIgnoreCase(head.NameOf(field), name);

    private static void Take(ref ReadOnlySpan<byte> field, ReadOnlySpan<byte> value) => field = field.IsEmpty && !value.IsEmpty ? value : Wrong;

    /// <summary>
    /// Whether a list of tags has this one, or is a star: whichever there is. A weak tag is that of a version that is as good as another, which is enough for who asks whether it has to be sent again, and not for
    /// who puts two parts together.
    /// </summary>
    private static bool Has(ReadOnlySpan<byte> list, ReadOnlySpan<byte> tag, bool isWeakEnough)
    {
        if (list.SequenceEqual("*"u8))
            return true;
        while (true)
        {
            list = list.TrimStart(", \t"u8);
            bool isWeak = list.StartsWith("W/"u8);
            if (isWeak)
                list = list[2..];
            if (list.IsEmpty || list[0] != '"' || list[1..].IndexOf((byte)'"') is not (>= 0 and var length))
                return false; // it is over, or is no list from here on
            if ((!isWeak || isWeakEnough) && list[..(length + 2)].SequenceEqual(tag))
                return true;
            list = list[(length + 2)..]; // a tag may have commas in it
        }
    }

    /// <summary>
    /// The one part that is asked for: <c>bytes=0-499</c>, <c>bytes=500-</c>, or the last ones, <c>bytes=-500</c>. Who asks for several gets the whole file, as from ASP.NET Core, and so does who asks for what
    /// means nothing: a server may always send all of it.
    /// </summary>
    private static Answer Find(ReadOnlySpan<byte> range, long length, out long from, out long count)
    {
        (from, count) = (0, length);
        ReadOnlySpan<byte> unit = "bytes="u8;
        if (length == 0 || range.Length < unit.Length || !Ascii.EqualsIgnoreCase(range[..unit.Length], unit))
            return Answer.Whole; // of nothing there is no part, not even for who asks for one of everything
        range = Grammar.Trim(range[unit.Length..]);
        int dash = range.IndexOf((byte)'-');
        if (dash < 0)
            return Answer.Whole;
        ReadOnlySpan<byte> first = range[..dash], last = range[(dash + 1)..];
        long end = long.MaxValue;
        if (first.IsEmpty)
        {
            if (!TryNumber(last, out long most))
                return Answer.Whole;
            if (most == 0)
                return Answer.NoSuchPart;
            count = Math.Min(most, length);
            from = length - count;
            return Answer.Part;
        }

        if (!TryNumber(first, out long begin) || (!last.IsEmpty && !TryNumber(last, out end)) || end < begin)
            return Answer.Whole;
        if (begin >= length)
            return Answer.NoSuchPart;
        from = begin;
        count = Math.Min(end, length - 1) - begin + 1;
        return Answer.Part;
    }

    /// <summary>Digits, and nothing else. One that is too large for us is past the end of any file.</summary>
    private static bool TryNumber(ReadOnlySpan<byte> text, out long number)
    {
        number = 0;
        if (text.IsEmpty || text.IndexOfAnyExceptInRange((byte)'0', (byte)'9') >= 0)
            return false;
        text = text.TrimStart((byte)'0');
        if (!text.IsEmpty && !Grammar.TryParseLength(text, out number))
            number = long.MaxValue;
        return true;
    }
}
