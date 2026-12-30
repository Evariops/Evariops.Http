using System.Runtime.Versioning;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Tests;

/// <summary>What the machine that runs the tests has, and not every one does.</summary>
internal static class Here
{
    /// <summary>io_uring, which only Linux has, and not in every container.</summary>
    [SupportedOSPlatformGuard("linux")]
    public static bool HasRings => OperatingSystem.IsLinux() && RingTransport.IsAvailable();
}
