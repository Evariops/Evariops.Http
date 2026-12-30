using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>A time as HTTP writes it, by the second (RFC 9110, 5.6.7). Here, it is the seconds since 1970.</summary>
internal static class HttpDate
{
    public const int Length = 29;

    private const long First = -62_135_596_800, Last = 253_402_300_799; // of the years 1 and 9999

    private static readonly string[] s_obsolete = ["dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy"];

    /// <summary>The second that it is, as <see cref="Clock"/> last saw it: never one that has not begun.</summary>
    public static long Now => Clock.Now.Number + First;

    /// <summary>Writes one. Tells its length: 0 when HTTP has no name for that time.</summary>
    public static int Write(long time, Span<byte> into) =>
        time is >= First and <= Last && Utf8Formatter.TryFormat(DateTime.UnixEpoch.AddSeconds(time), into, out int length, 'R') ? length : 0;

    /// <summary>Reads one, in the form that it has today or in one of the two that it had, which are to be read still.</summary>
    public static bool TryRead(ReadOnlySpan<byte> text, out long time)
    {
        time = 0;
        if (Utf8Parser.TryParse(text, out DateTimeOffset date, out int used, 'R') && used == text.Length)
        {
            time = date.ToUnixTimeSeconds();
            return true;
        }

        const int Longest = 40; // Wednesday, 09-Nov-94 08:49:37 GMT
        if (text.Length > Longest)
            return false;
        Span<char> chars = stackalloc char[Longest];
        chars = chars[..Encoding.Latin1.GetChars(text, chars)];
        if (!DateTimeOffset.TryParseExact(chars, s_obsolete, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowInnerWhite, out date))
            return false;
        time = date.ToUnixTimeSeconds();
        return true;
    }
}
