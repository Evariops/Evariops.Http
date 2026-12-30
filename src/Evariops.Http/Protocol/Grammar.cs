using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>What HTTP lets a name, a value and a target be made of.</summary>
internal static class Grammar
{
    private static readonly SearchValues<byte> s_token = SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);
    private static readonly SearchValues<byte> s_lowercaseToken = SearchValues.Create("!#$%&'*+-.^_`|~0123456789abcdefghijklmnopqrstuvwxyz"u8);
    private static readonly SearchValues<byte> s_notInValues = SearchValues.Create([0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 127]);
    private static readonly SearchValues<byte> s_target = SearchValues.Create("!$%&'()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]_abcdefghijklmnopqrstuvwxyz~|{}^`\\\"<>"u8);
    private static readonly SearchValues<byte> s_authority = SearchValues.Create("!$%&'()*+,-.0123456789:;=ABCDEFGHIJKLMNOPQRSTUVWXYZ[]_abcdefghijklmnopqrstuvwxyz~"u8);

    private static readonly SearchValues<byte> s_scheme = SearchValues.Create("+-.0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    public static bool IsToken(ReadOnlySpan<byte> text) => !text.IsEmpty && text.IndexOfAnyExcept(s_token) < 0;
    public static bool IsLowercaseToken(ReadOnlySpan<byte> text) => !text.IsEmpty && text.IndexOfAnyExcept(s_lowercaseToken) < 0;
    public static bool IsValue(ReadOnlySpan<byte> text) => text.IndexOfAny(s_notInValues) < 0;

    /// <summary>The same, and no space around it: that is none of a value, and HTTP/2 and HTTP/3 have no place for it (RFC 9113, 8.2.1; RFC 9114, 10.3).</summary>
    public static bool IsWholeValue(ReadOnlySpan<byte> text) => IsValue(text) && (text.IsEmpty || (text[0] > ' ' && text[^1] > ' '));

    public static bool IsTarget(ReadOnlySpan<byte> text) => text.IndexOfAnyExcept(s_target) < 0;

    /// <summary>What a URI begins with, whether it is known or not (RFC 3986, 3.1).</summary>
    public static bool IsScheme(ReadOnlySpan<byte> text) => !text.IsEmpty && char.IsAsciiLetter((char)text[0]) && text.IndexOfAnyExcept(s_scheme) < 0;

    /// <summary>A host, and perhaps a port. Without the name of a user, which has no place there.</summary>
    public static bool IsAuthority(ReadOnlySpan<byte> text)
    {
        if (text.IndexOfAnyExcept(s_authority) >= 0 || text.Contains((byte)','))
            return false;
        int port;
        if (!text.IsEmpty && text[0] == '[')
        {
            int end = text.IndexOf((byte)']');
            if (end < 0 || (end + 1 < text.Length && text[end + 1] != ':'))
                return false;
            port = end + 1 < text.Length ? end + 1 : -1;
        }
        else
        {
            port = text.IndexOf((byte)':');
        }

        return port < 0 || text[(port + 1)..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;
    }

    public static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty || (text[0] > ' ' && text[^1] > ' '))
            return text;
        return text.Trim(" \t"u8);
    }

    /// <summary>A length as HTTP writes it: digits, and nothing else.</summary>
    public static bool TryParseLength(ReadOnlySpan<byte> text, out long length)
    {
        length = 0;
        if (text.IsEmpty || text.Length > 18)
            return false;
        foreach (byte digit in text)
        {
            if ((uint)(digit - '0') > 9)
                return false;
            length = length * 10 + (digit - '0');
        }

        return true;
    }

    /// <summary>Whether a list, such as that of Connection, has this element.</summary>
    public static bool Has(ReadOnlySpan<byte> list, ReadOnlySpan<byte> element)
    {
        while (!list.IsEmpty)
        {
            int comma = list.IndexOf((byte)',');
            ReadOnlySpan<byte> one = Trim(comma < 0 ? list : list[..comma]);
            if (one.Length == element.Length && Ascii.EqualsIgnoreCase(one, element))
                return true;
            list = comma < 0 ? default : list[(comma + 1)..];
        }

        return false;
    }

    /// <summary>Whether this coding is accepted: named, and not with a quality of 0.</summary>
    public static bool Accepts(ReadOnlySpan<byte> list, ReadOnlySpan<byte> coding)
    {
        while (!list.IsEmpty)
        {
            int comma = list.IndexOf((byte)',');
            ReadOnlySpan<byte> one = Trim(comma < 0 ? list : list[..comma]);
            list = comma < 0 ? default : list[(comma + 1)..];
            int parameter = one.IndexOf((byte)';');
            ReadOnlySpan<byte> name = parameter < 0 ? one : Trim(one[..parameter]);
            if (name.Length != coding.Length || !Ascii.EqualsIgnoreCase(name, coding))
                continue;
            if (parameter < 0)
                return true;
            ReadOnlySpan<byte> quality = Trim(one[(parameter + 1)..]);
            return !(quality.StartsWith("q="u8) && Utf8Parser.TryParse(quality[2..], out double q, out _) && q <= 0);
        }

        return false;
    }
}
