using System.Runtime.Versioning;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Tests;

/// <summary>What the machine that runs the tests has, and not every one does.</summary>
internal static class Here
{
    /// <summary>io_uring, which only Linux has, and not in every container. A CI has it, or fails: two hundred tests would be skipped there, and nobody would see it.</summary>
    [SupportedOSPlatformGuard("linux")]
    public static bool HasRings => OperatingSystem.IsLinux() && (RingTransport.IsAvailable() || MayLackThem());

    private static bool MayLackThem() =>
        Environment.GetEnvironmentVariable("CI") == "true" ? throw new PlatformNotSupportedException("A CI runs the tests of io_uring, and it is not to be had here.") : false;
}
