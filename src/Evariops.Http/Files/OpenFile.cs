using System.Runtime.Versioning;
using Evariops.IO.Rings.Transport;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Files;

/// <summary>A file that is open to be sent: on Linux by what a ring reads and sends it from, elsewhere by .NET alone. None, when it is <c>default</c>.</summary>
internal readonly struct OpenFile : IDisposable
{
    private readonly RingFileSource? _source;
    private readonly SafeFileHandle? _handle;
    private readonly long _length;

    private OpenFile(RingFileSource source) => (_source, _handle, _length) = (source, source.Handle, source.Length);

    private OpenFile(SafeFileHandle handle) => (_handle, _length) = (handle, RandomAccess.GetLength(handle));

    public bool IsOpen => _handle is not null;

    public SafeFileHandle Handle => _handle!;

    /// <summary>Its bytes, when it was opened.</summary>
    public long Length => _length;

    /// <summary>What a ring reads it from.</summary>
    [SupportedOSPlatform("linux")]
    public RingFileSource Source => _source!;

    /// <summary>None when it cannot be opened, or is no file. For who reads it at once.</summary>
    public static OpenFile TryOpen(string path)
    {
        if (OperatingSystem.IsLinux())
            return RingFileSource.TryOpen(path) is { } source ? new OpenFile(source) : default;
        try
        {
            return OpenByDotNet(path, FileOptions.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>The same, which says why it cannot be. For who reads it as its client takes it, and does not hold a thread meanwhile.</summary>
    /// <exception cref="IOException">There is none, or it cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">It is not for this process, or is no file.</exception>
    public static OpenFile Open(string path)
    {
        if (!OperatingSystem.IsLinux())
            return OpenByDotNet(path, FileOptions.Asynchronous);
        if (TryOpen(path) is { IsOpen: true } file)
            return file;
        File.OpenHandle(path).Dispose(); // which says why
        return TryOpen(path);
    }

    /// <summary>Whoever writes a new version may replace it, or remove it, while it is sent. That is so on Linux without being asked for.</summary>
    private static OpenFile OpenByDotNet(string path, FileOptions options) =>
        new(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options));

    /// <summary>What of it is in the system's memory: -1 when a disk is to be waited for. Where the system does not say, it is waited for here.</summary>
    public int TryRead(long offset, Span<byte> into) => OperatingSystem.IsLinux() ? Source.TryRead(offset, into) : RandomAccess.Read(Handle, into, offset);

    public void Dispose()
    {
        if (_source is not null)
            _source.Dispose(); // and the handle, which is its own
        else
            _handle?.Dispose();
    }
}
