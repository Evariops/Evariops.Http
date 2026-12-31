using Evariops.Http.Tls;

namespace Evariops.Http;

/// <summary>What this library adds to a server that is built: the algorithms of AWS-LC.</summary>
public static class AwsLcBuilderExtensions
{
    /// <summary>
    /// Has the TLS of a server made by AWS-LC, that of HTTP/3 too, in the place of the system's OpenSSL: a new connection takes half as long, or less. Clients see no difference. A server that has it does not start where it is not to be
    /// had (<see cref="AwsLcCryptography.IsSupported"/>).
    /// </summary>
    /// <param name="builder">The server that is built.</param>
    /// <returns>The builder.</returns>
    public static HttpServerBuilder UseAwsLc(this HttpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseCryptography(AwsLcCryptography.Instance);
    }
}
