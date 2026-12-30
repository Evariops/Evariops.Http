using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>What tells a file from another, and from itself before a change. That of none is of zeros alone.</summary>
/// <param name="File">What its file system calls it: an inode of 64 bits on Linux and an identifier of as many on NTFS, one of 128 on ReFS.</param>
/// <param name="Volume">Which file system.</param>
/// <param name="Size">Its bytes.</param>
/// <param name="Modified">When its bytes changed last, in seconds since 1970.</param>
/// <param name="ModifiedNanoseconds">And what is beyond them.</param>
/// <param name="Changed">When anything of it did, which nobody can set.</param>
/// <param name="ChangedNanoseconds">And what is beyond.</param>
internal readonly record struct FileIdentity(UInt128 File, ulong Volume, ulong Size, long Modified, uint ModifiedNanoseconds, long Changed, uint ChangedNanoseconds)
{
    /// <summary>That of the file that a path names now, links followed. False when there is none, or it is no file.</summary>
    /// <param name="path">Its path, in UTF-8 (<see cref="FileNames.KeyOf"/>).</param>
    /// <param name="identity">What it is.</param>
    [SkipLocalsInit]
    public static unsafe bool TryRead(ReadOnlySpan<byte> path, out FileIdentity identity)
    {
        identity = default;
        if (!OperatingSystem.IsLinux())
            return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) && TryReadOfWindows(path, out identity);
        const int Longest = 4096; // PATH_MAX, its 0 included: the kernel takes no longer one
        if (path.Length >= Longest)
            return false;
        Span<byte> text = path.Length < 256 ? stackalloc byte[256] : stackalloc byte[Longest];
        path.CopyTo(text);
        text[path.Length] = 0;
        LinuxFile stat;
        bool isFound;
        fixed (byte* name = text)
            isFound = LinuxFile.TryRead(name, &stat);
        return isFound && TryRead(in stat, out identity);
    }

    [SupportedOSPlatform("windows10.0.26100")]
    [SkipLocalsInit]
    private static unsafe bool TryReadOfWindows(ReadOnlySpan<byte> path, out FileIdentity identity)
    {
        const int Short = 1024; // in UTF-16 a text never has more characters than it has bytes in UTF-8
        Span<char> text = path.Length < Short ? stackalloc char[Short] : new char[path.Length + 1];
        if (Encoding.UTF8.TryGetChars(path, text, out int length) && length < text.Length)
        {
            text[length] = '\0';
            fixed (char* name = text)
                return WindowsFile.TryRead(name, out identity);
        }

        identity = default;
        return false;
    }

    /// <summary>That of a file that is open.</summary>
    public static unsafe bool TryRead(SafeFileHandle file, out FileIdentity identity)
    {
        identity = default;
        if (OperatingSystem.IsWindows())
            return WindowsFile.TryRead(file, out identity);
        LinuxFile stat;
        return OperatingSystem.IsLinux() && LinuxFile.TryRead((int)file.DangerousGetHandle(), &stat) && TryRead(in stat, out identity);
    }

    [SupportedOSPlatform("linux")]
    private static bool TryRead(in LinuxFile stat, out FileIdentity identity)
    {
        identity = new(stat.Inode, (ulong)stat.DeviceMajor << 32 | stat.DeviceMinor, stat.Size, stat.Modified, stat.ModifiedNanoseconds, stat.Changed, stat.ChangedNanoseconds);
        return stat.IsRegularFile;
    }
}
