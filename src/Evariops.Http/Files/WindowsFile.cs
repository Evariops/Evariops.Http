using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>What Windows tells of a file.</summary>
/// <remarks>
/// NTFS names a file by 64 bits and ReFS by 128: Windows gives both as 128, those of NTFS with zeros above. A file system that has no such name (FAT, some shares) has one of 64 bits, which is asked for by another way.
/// </remarks>
internal static unsafe partial class WindowsFile
{
    private const uint Directory = 0x10, Device = 0x40, ReparsePoint = 0x400;

    /// <summary>FILE_STAT_BASIC_INFORMATION, 104 bytes: only the fields that are read here.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    internal struct Status
    {
        [FieldOffset(0)] public ulong ShortId;
        [FieldOffset(24)] public long Modified;
        [FieldOffset(32)] public long Changed;
        [FieldOffset(48)] public ulong Size;
        [FieldOffset(56)] public uint Attributes;
        [FieldOffset(80)] public ulong Volume;
        [FieldOffset(88)] public ulong Id;
        [FieldOffset(96)] public ulong IdAbove;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public long Created, Accessed, Modified, Changed;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInformation
    {
        public ulong Allocated, Size;
        public uint Links;
        public byte IsToBeDeleted, IsDirectory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInformation
    {
        public ulong Volume, Id, IdAbove;
    }

    /// <summary>BY_HANDLE_FILE_INFORMATION, 52 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FormerInformation
    {
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint IdHigh;
        [FieldOffset(48)] public uint IdLow;
    }

    /// <summary>What a path names now, links followed. Its text ends with a 0. False when it names nothing, or cannot be looked at.</summary>
    [SupportedOSPlatform("windows10.0.26100")]
    public static bool TryRead(char* path, out FileIdentity identity)
    {
        const int StatusByName = 3; // FileStatBasicByNameInfo
        identity = default;
        Status status;
        if (GetFileInformationByName(path, StatusByName, &status, (uint)sizeof(Status)) != 0)
        {
            if ((status.Attributes & (Directory | ReparsePoint)) != ReparsePoint)
                return TryRead(in status, out identity);
        }
        else if (IsForSure(Marshal.GetLastPInvokeError()))
        {
            return false;
        }

        // That was what a link is, and not what it leads to: this has to be opened. So it is with a file whose bytes are elsewhere, as those that a volume keeps once for all who have the same, and where the
        // file system cannot be asked by a name
        const uint ReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, EvenDirectories = 0x02000000;
        using SafeFileHandle file = CreateFileW(path, ReadAttributes, ShareAll, null, OpenExisting, EvenDirectories, 0);
        return !file.IsInvalid && TryRead(file, out identity);
    }

    /// <summary>Whether an error says that there is no such file, or none that can be reached, and not that this could not be asked.</summary>
    private static bool IsForSure(int error)
    {
        const int FileNotFound = 2, PathNotFound = 3, NotReady = 21, BadPath = 53, BadShare = 67, InvalidName = 123, BadPathName = 161, TooLong = 206;
        return error is FileNotFound or PathNotFound or NotReady or BadPath or BadShare or InvalidName or BadPathName or TooLong;
    }

    /// <summary>The same, of an open file.</summary>
    [SupportedOSPlatform("windows")]
    public static bool TryRead(SafeFileHandle file, out FileIdentity identity)
    {
        const int Basic = 0, Standard = 1, Id = 18;
        identity = default;
        BasicInformation basic;
        StandardInformation standard;
        if (GetFileInformationByHandleEx(file, Basic, &basic, (uint)sizeof(BasicInformation)) == 0 || GetFileInformationByHandleEx(file, Standard, &standard, (uint)sizeof(StandardInformation)) == 0)
            return false;
        var status = new Status { Modified = basic.Modified, Changed = basic.Changed, Size = standard.Size, Attributes = basic.Attributes };
        IdInformation id;
        FormerInformation former;
        if (GetFileInformationByHandleEx(file, Id, &id, (uint)sizeof(IdInformation)) != 0)
            (status.Volume, status.Id, status.IdAbove) = (id.Volume, id.Id, id.IdAbove);
        else if (GetFileInformationByHandle(file, &former) != 0)
            (status.Volume, status.ShortId) = (former.Volume, (ulong)former.IdHigh << 32 | former.IdLow);
        else
            return false;
        return TryRead(in status, out identity);
    }

    /// <summary>False when it is no file.</summary>
    internal static bool TryRead(in Status status, out FileIdentity identity)
    {
        var id = new UInt128(status.IdAbove, status.Id);
        (long modified, uint modifiedNanoseconds) = TimeOf(status.Modified);
        (long changed, uint changedNanoseconds) = TimeOf(status.Changed == 0 ? status.Modified : status.Changed); // which FAT does not know
        // Of the volume the 32 bits that every way of asking gives: a file has to be the same by its name and once it is open
        identity = new(id == UInt128.Zero ? status.ShortId : id, (uint)status.Volume, status.Size, modified, modifiedNanoseconds, changed, changedNanoseconds);
        return (status.Attributes & (Directory | Device)) == 0;
    }

    /// <summary>A time of Windows, which counts tenths of a microsecond since 1601, as seconds since 1970 and what is beyond them.</summary>
    internal static (long Seconds, uint Nanoseconds) TimeOf(long fileTime)
    {
        const long From1601To1970 = 11_644_473_600;
        (long seconds, long rest) = Math.DivRem(fileTime, TimeSpan.TicksPerSecond); // none is before 1601
        return (seconds - From1601To1970, (uint)(rest * TimeSpan.NanosecondsPerTick));
    }

    // That is where Windows has it, and not in kernel32
    [LibraryImport("api-ms-win-core-file-l2-1-4.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetFileInformationByName(char* path, int what, void* into, uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetFileInformationByHandleEx(SafeFileHandle file, int what, void* into, uint size);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetFileInformationByHandle(SafeFileHandle file, FormerInformation* into);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFileW(char* path, uint access, uint share, void* security, uint how, uint flags, nint template);
}
