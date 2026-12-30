using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// By whose algorithms the servers of the tests have their TLS: those of .NET. Some tests have those of AWS-LC beside, and with <c>EVARIOPS_CRYPTOGRAPHY=aws-lc</c> all do. What a client does is
/// .NET's or OpenSSL's always, so that nothing agrees with itself alone.
/// </summary>
internal static class UnderTest
{
    public static TlsCryptography Cryptography { get; } = Environment.GetEnvironmentVariable("EVARIOPS_CRYPTOGRAPHY") switch
    {
        null or "" or "dotnet" => TlsCryptography.DotNet,
        "aws-lc" => AwsLcCryptography.IsSupported ? AwsLcCryptography.Instance : throw new PlatformNotSupportedException("AWS-LC is not there: src/Evariops.Http.AwsLc/AwsLc.targets says how to make it."),
        string other => throw new NotSupportedException($"There is no cryptography named {other}."),
    };

    /// <summary>AWS-LC, for a test that is of it, or that is skipped where it was not made.</summary>
    public static TlsCryptography AwsLc
    {
        get
        {
            Assert.SkipUnless(AwsLcCryptography.IsSupported, "AWS-LC was not made here.");
            return AwsLcCryptography.Instance;
        }
    }
}
