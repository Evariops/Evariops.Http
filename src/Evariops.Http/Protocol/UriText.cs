using System.Buffers;
using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>The escapes and the paths of a URI (RFC 3986).</summary>
internal static class UriText
{
    private static readonly SearchValues<byte> s_unreserved = SearchValues.Create("-.0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz~"u8);

    /// <summary>The byte that an escape stands for. False when no two hexadecimal digits follow its percent sign.</summary>
    private static bool TryReadEscape(ReadOnlySpan<byte> text, out byte value)
    {
        value = 0;
        if (text.Length < 3 || !char.IsAsciiHexDigit((char)text[1]) || !char.IsAsciiHexDigit((char)text[2]))
            return false;
        value = (byte)((ValueOf(text[1]) << 4) | ValueOf(text[2]));
        return true;
    }

    private static int ValueOf(byte digit) => digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10;

    /// <summary>The bytes that a text stands for, no more than it has. False when an escape is not whole.</summary>
    public static bool TryUnescape(ReadOnlySpan<byte> text, Span<byte> into, out int length)
    {
        length = 0;
        for (int i = 0; i < text.Length; i++)
        {
            byte c = text[i];
            if (c == '%')
            {
                if (!TryReadEscape(text[i..], out c))
                    return false;
                i += 2;
            }

            into[length++] = c;
        }

        return true;
    }

    /// <summary>The same of a field of a form, or of a query: a plus sign is a space, and an escape that is not whole is the text that it is (URL Standard, 5.1). Gives the length.</summary>
    public static int UnescapeForm(ReadOnlySpan<byte> text, Span<byte> into)
    {
        int length = 0;
        for (int i = 0; i < text.Length; i++)
        {
            byte c = text[i];
            if (c == '+')
            {
                c = (byte)' ';
            }
            else if (c == '%' && TryReadEscape(text[i..], out byte value))
            {
                c = value;
                i += 2;
            }

            into[length++] = c;
        }

        return length;
    }

    /// <summary>Whether a path may be written otherwise than its normal form: most are that already. One with a name that begins with a dot is looked at for nothing.</summary>
    public static bool MayNotBeNormal(ReadOnlySpan<byte> path)
    {
        for (int at = 0; path[at..].IndexOfAny((byte)'%', (byte)'.') is >= 0 and var next; at++)
        {
            at += next;
            if (path[at] == '%' || (at > 0 && path[at - 1] == '/'))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The one form of all the paths that mean the same (RFC 3986, 6.2.2): what is escaped without need is not, other escapes are in upper case, and segments of one dot or two are followed. An escaped slash
    /// stays escaped: it is part of a name, and ends none.
    /// </summary>
    /// <param name="path">A path that begins with a slash.</param>
    /// <param name="into">Where its normal form goes, which is no longer.</param>
    /// <param name="length">The length of that.</param>
    /// <returns>False when an escape is not whole.</returns>
    public static bool TryNormalize(ReadOnlySpan<byte> path, Span<byte> into, out int length)
    {
        length = 0;
        for (int i = 0; i < path.Length; i++)
        {
            byte c = path[i];
            if (c != '%')
            {
                into[length++] = c;
                continue;
            }

            if (!TryReadEscape(path[i..], out byte value))
                return false;
            i += 2;
            if (s_unreserved.Contains(value))
                into[length++] = value;
            else
                length += WriteEscape(value, into[length..]);
        }

        length = FollowDots(into[..length]);
        return true;
    }

    private static int WriteEscape(byte value, Span<byte> into)
    {
        ReadOnlySpan<byte> digits = "0123456789ABCDEF"u8;
        into[0] = (byte)'%';
        into[1] = digits[value >> 4];
        into[2] = digits[value & 15];
        return 3;
    }

    /// <summary>Takes the segments of dots out of a path (RFC 3986, 5.2.4), in its place. Nothing is above the root. Gives what is left of its length.</summary>
    private static int FollowDots(Span<byte> path)
    {
        int length = 0;
        for (int from = 0, end; from < path.Length; from = end)
        {
            int next = path[(from + 1)..].IndexOf((byte)'/');
            end = next < 0 ? path.Length : from + 1 + next;
            ReadOnlySpan<byte> segment = path[(from + 1)..end];
            bool isUp = segment.SequenceEqual(".."u8);
            if (!isUp && !segment.SequenceEqual("."u8))
            {
                path[from..end].CopyTo(path[length..]);
                length += end - from;
                continue;
            }

            if (isUp)
                length = Math.Max(path[..length].LastIndexOf((byte)'/'), 0);
            if (end == path.Length)
                path[length++] = (byte)'/'; // what it leads to is a directory
        }

        return length;
    }

    private static readonly SearchValues<char> s_ofReferences = SearchValues.Create("!#$%&'()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]_abcdefghijklmnopqrstuvwxyz~");

    /// <summary>How many bytes of a reference a character takes at the most: three in UTF-8, each of which is escaped.</summary>
    public const int MostPerChar = 9;

    /// <summary>
    /// A reference to a URI as a program writes it: what none can have is escaped, a backslash among it, which browsers take for a slash. What is escaped already stays as it is. Gives the length.
    /// </summary>
    public static int WriteReference(ReadOnlySpan<char> text, Span<byte> into)
    {
        int fine = text.IndexOfAnyExcept(s_ofReferences);
        int length = Encoding.ASCII.GetBytes(fine < 0 ? text : text[..fine], into);
        if (fine < 0)
            return length; // as most are
        Span<byte> utf8 = stackalloc byte[4];
        foreach (Rune rune in text[fine..].EnumerateRunes())
        {
            foreach (byte c in utf8[..rune.EncodeToUtf8(utf8)])
            {
                if (s_ofReferences.Contains((char)c))
                    into[length++] = c;
                else
                    length += WriteEscape(c, into[length..]);
            }
        }

        return length;
    }

    private static readonly SearchValues<byte> s_ofCookies = SearchValues.Create("!#$&'()*+-./0123456789:<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_`abcdefghijklmnopqrstuvwxyz{|}~"u8);

    /// <summary>The value of a cookie as a program gives it: what none can have is escaped, and the percent sign, so that it is read as it was (<see cref="HttpRequest.TryGetCookie"/>). Gives the length, three times that of the value at the most.</summary>
    public static int WriteCookie(ReadOnlySpan<byte> value, Span<byte> into)
    {
        int length = 0;
        foreach (byte c in value)
        {
            if (s_ofCookies.Contains(c))
                into[length++] = c;
            else
                length += WriteEscape(c, into[length..]);
        }

        return length;
    }

    /// <summary>The normal form of a path as a program writes it: what a URI cannot have, as a space or a letter with an accent, is escaped.</summary>
    /// <returns>Null when it is no path.</returns>
    public static byte[]? PathOf(string text)
    {
        if (!text.StartsWith('/') || text.Contains('?'))
            return null;
        byte[] bytes = Encoding.UTF8.GetBytes(text), escaped = new byte[bytes.Length * 3];
        int length = 0;
        foreach (byte c in bytes)
        {
            if (Grammar.IsTarget([c]))
                escaped[length++] = c;
            else
                length += WriteEscape(c, escaped.AsSpan(length));
        }

        var path = new byte[length];
        return TryNormalize(escaped.AsSpan(0, length), path, out length) ? path[..length] : null;
    }
}
