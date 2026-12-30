using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Evariops.Http.Files;

/// <summary>What Linux tells of a file: struct statx, 256 bytes, of which there are only the fields that are read here.</summary>
[SupportedOSPlatform("linux")]
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LinuxFile
{
    [FieldOffset(28)] public ushort Mode;
    [FieldOffset(32)] public ulong Inode;
    [FieldOffset(40)] public ulong Size;
    [FieldOffset(96)] public long Changed;
    [FieldOffset(104)] public uint ChangedNanoseconds;
    [FieldOffset(112)] public long Modified;
    [FieldOffset(120)] public uint ModifiedNanoseconds;
    [FieldOffset(136)] public uint DeviceMajor;
    [FieldOffset(140)] public uint DeviceMinor;

    private const int AT_FDCWD = -100, AT_EMPTY_PATH = 0x1000;
    private const uint STATX_TYPE = 0x1, STATX_MTIME = 0x40, STATX_CTIME = 0x80, STATX_INO = 0x100, STATX_SIZE = 0x200;
    private const uint Asked = STATX_TYPE | STATX_INO | STATX_SIZE | STATX_MTIME | STATX_CTIME;

    public readonly bool IsRegularFile
    {
        get
        {
            const int S_IFMT = 0xF000, S_IFREG = 0x8000;
            return (Mode & S_IFMT) == S_IFREG;
        }
    }

    /// <summary>What a path names now, links followed. Its text ends with a 0. False when it names nothing, or cannot be looked at.</summary>
    public static unsafe bool TryRead(byte* path, LinuxFile* status) => statx(AT_FDCWD, path, 0, Asked, status) == 0;

    /// <summary>The same, of an open file.</summary>
    public static unsafe bool TryRead(int file, LinuxFile* status)
    {
        byte none = 0;
        return statx(file, &none, AT_EMPTY_PATH, Asked, status) == 0;
    }

    [DllImport("libc")]
    private static extern unsafe int statx(int directory, byte* path, int flags, uint mask, LinuxFile* into);
}
