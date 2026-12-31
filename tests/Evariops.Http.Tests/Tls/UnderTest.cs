using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// By whose algorithms the servers of the tests have their TLS: those of .NET. Some tests have those of AWS-LC beside, and with <c>EVARIOPS_CRYPTOGRAPHY=aws-lc</c> all do. What a client does is
/// .NET's or OpenSSL's always, so that nothing agrees with itself alone.
/// </summary>
internal static class UnderTest
{
    private static readonly string? s_told = Environment.GetEnvironmentVariable("EVARIOPS_CRYPTOGRAPHY");

    public static TlsCryptography Cryptography { get; } = s_told switch
    {
        null or "" or "dotnet" => TlsCryptography.OfSystem,
        "aws-lc" => AwsLcCryptography.IsSupported ? AwsLcCryptography.Instance : throw new PlatformNotSupportedException("AWS-LC is not there: src/Evariops.Http.AwsLc/AwsLc.targets says how to make it."),
        string other => throw new NotSupportedException($"There is no cryptography named {other}."),
    };

    /// <summary>AWS-LC, for a test that is of it, or that is skipped where it was not made. Who asks for it (<c>EVARIOPS_CRYPTOGRAPHY=aws-lc</c>) sees that fail.</summary>
    public static TlsCryptography AwsLc
    {
        get
        {
            Assert.SkipUnless(AwsLcCryptography.IsSupported || s_told == "aws-lc", AwsLcCryptography.Instance.Lacks);
            Assert.True(AwsLcCryptography.IsSupported, AwsLcCryptography.Instance.Lacks);
            return AwsLcCryptography.Instance;
        }
    }
}

/// <summary>For tests of something else than what goes with what: any key exchange goes with any signature.</summary>
internal static class UsualTls
{
    extension(TlsSignature signature)
    {
        /// <summary>The key exchanges that the clients have which take such a signature, for most of them.</summary>
        public TlsKeyExchanges Exchanges => signature == TlsSignature.MLDsa87 ? TlsKeyExchanges.MLKem1024 : signature == TlsSignature.EcdsaP384 ? TlsKeyExchanges.X25519MLKem768 : TlsKeyExchanges.X25519MLKem768 | TlsKeyExchanges.X25519;
    }

    /// <summary>Those that go with several certificates.</summary>
    public static TlsKeyExchanges Usual(this TlsCertificate[] certificates) => certificates.Aggregate(default(TlsKeyExchanges), static (all, c) => all | c.Signature.Exchanges);

    /// <summary>Gives a server these certificates, with the key exchanges that go with them, by the algorithms that all tests have.</summary>
    public static HttpServerBuilder UseUsual(this HttpServerBuilder builder, params TlsCertificate[] certificates)
    {
        builder.UseCryptography(UnderTest.Cryptography).UseCertificate(certificates);
        return certificates.Length == 0 ? builder : builder.UseKeyExchanges(certificates.Usual());
    }

    /// <summary>Whether a server can have such a certificate here, and those key exchanges.</summary>
    public static bool Supports(this TlsCryptography cryptography, TlsSignature signature) => cryptography.Supports(signature.Exchanges) && (signature != TlsSignature.MLDsa87 || MLDsa.IsSupported);
}
