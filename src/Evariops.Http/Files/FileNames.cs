using System.Buffers;
using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Files;

/// <summary>What files are called: by clients, by the application, and by the system. What Windows has of its own is told as an argument, so that it is tried on any system.</summary>
internal static class FileNames
{
    /// <summary>The longest that a client may ask for, below its directory.</summary>
    public const int Most = 512;

    /// <summary>What no name of a file has. On Windows a colon would lead to what a file has beside its bytes (<c>a.txt::$DATA</c> is <c>a.txt</c>), and the others are of no name at all.</summary>
    private static readonly SearchValues<byte> s_never = SearchValues.Create([0, (byte)'\\']),
        s_neverOnWindows = SearchValues.Create([.. Enumerable.Range(0, 32).Select(static b => (byte)b), .. "\\:*?\"<>|"u8]);

    /// <summary>
    /// What <see cref="FileCache"/> knows a file by, in UTF-8: the whole path of it, as the system takes it. Windows takes that one as it is written: no name in it is that of a device (<c>NUL</c>, <c>COM1</c>), none loses
    /// the points and the spaces that it ends with and is then another, and it may be longer than 260 characters.
    /// </summary>
    public static byte[] KeyOf(string path) => Encoding.UTF8.GetBytes(Whole(path));

    /// <summary>The same, as a text.</summary>
    public static string Whole(string path)
    {
        path = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? AsItIs(path) : path;
    }

    /// <summary>A whole path of Windows, of which it changes nothing any more: <c>\\?\C:\site</c>, <c>\\?\UNC\server\share</c>.</summary>
    internal static string AsItIs(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? string.Concat(@"\\?\UNC\", path.AsSpan(2))
        : @"\\?\" + path;

    /// <summary>A name below a directory, of what a client asked for: no part of it goes up, nor starts anew.</summary>
    /// <param name="path">What was asked for, in the one form of what means the same (<see cref="HttpRequest.Path"/>).</param>
    /// <param name="into">Where the name goes, which has <see cref="Most"/> bytes.</param>
    /// <param name="isOfWindows">Whether it is for Windows, whose names have more that they cannot be.</param>
    /// <param name="length">Its bytes.</param>
    public static bool TryRead(ReadOnlySpan<byte> path, Span<byte> into, bool isOfWindows, out int length)
    {
        length = 0;
        if (path.IsEmpty || path.Length > Most || path.IndexOf("%2F"u8) >= 0 || !UriText.TryUnescape(path, into, out length))
            return false; // a slash that is part of a name is in no name here, and would hide from the routes where it leads
        return IsBelow(into[..length], isOfWindows);
    }

    /// <summary>The file of a name below a directory, as <see cref="KeyOf"/> has it: the name may be a client's.</summary>
    /// <returns>Null when it is no name, or leads elsewhere.</returns>
    public static byte[]? KeyBelow(string directory, string name)
    {
        byte[] root = RootOf(directory), key = new byte[root.Length + Encoding.UTF8.GetByteCount(name)];
        root.CopyTo(key, 0);
        int length = Encoding.UTF8.GetBytes(name, key.AsSpan(root.Length));
        return length is > 0 and <= Most && IsBelow(key.AsSpan(root.Length), OperatingSystem.IsWindows()) ? key : null;
    }

    /// <summary>A directory, as the names of its files begin.</summary>
    public static byte[] RootOf(string directory)
    {
        directory = Whole(directory);
        return Encoding.UTF8.GetBytes(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar);
    }

    /// <summary>Whether no part of a name goes up, nor starts anew. On Windows it is then written as the system takes it.</summary>
    private static bool IsBelow(Span<byte> whole, bool isOfWindows)
    {
        if (whole.ContainsAny(isOfWindows ? s_neverOnWindows : s_never))
            return false;
        ReadOnlySpan<byte> name = whole;
        while (true)
        {
            int end = name.IndexOf((byte)'/');
            ReadOnlySpan<byte> one = end < 0 ? name : name[..end];
            if (one.IsEmpty || one.SequenceEqual("."u8) || one.SequenceEqual(".."u8))
                return false;
            if (end < 0)
                break;
            name = name[(end + 1)..];
        }

        if (isOfWindows)
            whole.Replace((byte)'/', (byte)'\\');
        return true;
    }

    /// <summary>A number for a path, that nobody can foresee: files may have the names that clients gave them. On Windows <c>A.txt</c> is <c>a.txt</c>, and is not to be kept once for each way to write it.</summary>
    public static int HashOf(ReadOnlySpan<byte> path, bool isOfWindows)
    {
        const int Short = 1024;
        var hash = new HashCode();
        if (isOfWindows)
        {
            Span<byte> lower = path.Length <= Short ? stackalloc byte[path.Length] : new byte[path.Length];
            for (int i = 0; i < path.Length; i++)
                lower[i] = Lower(path[i]);
            hash.AddBytes(lower);
        }
        else
        {
            hash.AddBytes(path);
        }

        return hash.ToHashCode();
    }

    /// <summary>Whether two paths are of one file. Letters beyond those of ASCII are not looked at closely: the file is then kept twice at the most, and never taken for another (<see cref="FileIdentity"/>).</summary>
    public static bool AreSame(ReadOnlySpan<byte> one, ReadOnlySpan<byte> other, bool isOfWindows)
    {
        if (!isOfWindows || one.Length != other.Length)
            return one.SequenceEqual(other);
        for (int i = 0; i < one.Length; i++)
        {
            if (Lower(one[i]) != Lower(other[i]))
                return false;
        }

        return true;
    }

    private static byte Lower(byte letter) => letter is >= (byte)'A' and <= (byte)'Z' ? (byte)(letter | 0x20) : letter;
}
