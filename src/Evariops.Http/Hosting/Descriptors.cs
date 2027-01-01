using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Evariops.Http.Hosting;

/// <summary>
/// The files that the process may have open, of which each connection is one. .NET opens one for each thread that it makes, and ends the process when it cannot: a thousand clients that stayed were the end of a server that could
/// have 1,024. So the last are not for connections: the kernel keeps those that come then, until others have left. The rings do the same. Windows has no such limit.
/// </summary>
internal sealed class Descriptors
{
    /// <summary>As if the process could have no more (tests); 0: as it is.</summary>
    public volatile int Pretended;

    private int _keptFrom; // none of the numbers from there on is for a connection
    private int _last;     // number that one had, or that the next would have: the lowest that is free, which says it all

    /// <summary>How many the process may have: that may change while it runs.</summary>
    public int Most { get; private set; }

    /// <summary>A connection has this one.</summary>
    public void Take(Socket accepted) => _last = OperatingSystem.IsLinux() ? (int)accepted.Handle : 0;

    /// <summary>Whether those that are left are for the rest of the process. The kernel is asked only if the last one said so.</summary>
    public bool AreFew()
    {
        if (_last < _keptFrom || !OperatingSystem.IsLinux())
            return false;
        Most = Pretended is > 0 and var most ? most : Limit();
        _keptFrom = Most - Math.Clamp(Most / 16, 32, 1024);
        try
        {
            using var next = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Take(next);
        }
        catch (SocketException)
        {
            return true; // there is none
        }

        return _last >= _keptFrom;
    }

    [SupportedOSPlatform("linux")]
    private static int Limit()
    {
        const int OfFiles = 7; // RLIMIT_NOFILE
        return getrlimit(OfFiles, out Limits its) == 0 ? (int)Math.Min(its.Now, int.MaxValue) : int.MaxValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public ulong Now, Most;
    }

    [DllImport("libc")]
    private static extern int getrlimit(int resource, out Limits limits);
}
