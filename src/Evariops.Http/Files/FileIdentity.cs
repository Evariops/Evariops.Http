using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>What tells a file from another, and from itself before a change. That of none is of zeros alone.</summary>
internal readonly record struct FileIdentity(ulong Inode, uint DeviceMajor, uint DeviceMinor, ulong Size, long Modified, uint ModifiedNanoseconds, long Changed, uint ChangedNanoseconds)
{
    /// <summary>That of the file that a path names now, links followed. False when there is none, or it is no file.</summary>
    /// <param name="path">Its path, in UTF-8.</param>
    /// <param name="identity">What it is.</param>
    [SkipLocalsInit]
    public static unsafe bool TryRead(ReadOnlySpan<byte> path, out FileIdentity identity)
    {
        const int Longest = 4096; // PATH_MAX, its 0 included: the kernel takes no longer one
        identity = default;
        if (path.Length >= Longest)
            return false;
        Span<byte> text = path.Length < 256 ? stackalloc byte[256] : stackalloc byte[Longest];
        path.CopyTo(text);
        text[path.Length] = 0;
        FileStatus stat;
        bool isFound;
        fixed (byte* name = text)
            isFound = FileStatus.TryRead(name, &stat);
        return isFound && TryRead(in stat, out identity);
    }

    /// <summary>That of a file that is open.</summary>
    public static unsafe bool TryRead(SafeFileHandle file, out FileIdentity identity)
    {
        identity = default;
        FileStatus stat;
        return FileStatus.TryRead((int)file.DangerousGetHandle(), &stat) && TryRead(in stat, out identity);
    }

    private static bool TryRead(in FileStatus stat, out FileIdentity identity)
    {
        identity = new(stat.Inode, stat.DeviceMajor, stat.DeviceMinor, stat.Size, stat.Modified, stat.ModifiedNanoseconds, stat.Changed, stat.ChangedNanoseconds);
        return stat.IsRegularFile;
    }
}
