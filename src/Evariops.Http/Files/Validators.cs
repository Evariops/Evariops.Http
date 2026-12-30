using System.Buffers.Text;
using System.Runtime.CompilerServices;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>
/// What tells one version of a file from the others (RFC 9110, 8.8). A client that has one says which, and is not sent the same again, nor the end of another. Neither is given while two versions could still have
/// the same: a file is written to more than once within a second.
/// </summary>
internal readonly ref struct Validators
{
    /// <summary>The room that those of a file take, at most (<see cref="Of"/>).</summary>
    public const int Most = MostTag + HttpDate.Length;

    private const int MostTag = 40;

    /// <param name="tag">Its tag, quotes included.</param>
    /// <param name="date">When it was modified, as text. Nothing: there is no text for it.</param>
    /// <param name="modified">The same, in seconds since 1970.</param>
    public Validators(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> date, long modified)
    {
        Tag = tag;
        Date = modified < HttpDate.Now ? date : default; // nor is there one of a time to come
        Modified = modified;
    }

    /// <summary>Its tag, which another version does not have. Nothing, when that is not sure.</summary>
    public ReadOnlySpan<byte> Tag { get; }

    /// <summary>When it was modified. Nothing, when another version could have the same.</summary>
    public ReadOnlySpan<byte> Date { get; }

    /// <summary>When it was, whether another version could have the same or not.</summary>
    public long Modified { get; }

    /// <summary>A tag made of the bytes themselves: it is the same on every machine that serves them, and tells two versions apart whatever their dates say.</summary>
    public static byte[] TagOf(ReadOnlySpan<byte> contents)
    {
        var tag = new byte[18];
        tag[0] = tag[^1] = (byte)'"';
        Utf8Formatter.TryFormat(ContentHash.Of(contents), tag.AsSpan(1), out _, new('x', 16));
        return tag;
    }

    /// <summary>Those of a file whose bytes nobody has looked at: its tag is made of when it was modified, and of its size.</summary>
    /// <param name="file">What it is.</param>
    /// <param name="room">Where to write them, which has <see cref="Most"/> bytes.</param>
    [SkipLocalsInit]
    public static Validators Of(in FileIdentity file, Span<byte> room)
    {
        int length = 0;
        if (file.Changed < HttpDate.Now)
        {
            room[length++] = (byte)'"';
            Utf8Formatter.TryFormat(unchecked((ulong)file.Modified * 1_000_000_000 + file.ModifiedNanoseconds), room[length..], out int written, 'x');
            length += written;
            room[length++] = (byte)'-';
            Utf8Formatter.TryFormat(file.Size, room[length..], out written, 'x');
            length += written;
            room[length++] = (byte)'"';
        }

        Span<byte> date = room[MostTag..];
        return new Validators(room[..length], date[..HttpDate.Write(file.Modified, date)], file.Modified);
    }
}
