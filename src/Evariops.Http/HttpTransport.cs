namespace Evariops.Http;

/// <summary>What carries the connections of a server.</summary>
public enum HttpTransport
{
    /// <summary>io_uring where the system has it, .NET's sockets elsewhere: on Windows, and in a container that refuses it.</summary>
    Automatic,

    /// <summary>io_uring, by Evariops.IO.Rings. The server does not start without it, and Linux alone has it.</summary>
    Rings,

    /// <summary>The sockets of .NET.</summary>
    Sockets,
}
