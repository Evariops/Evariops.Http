using System.Net;
using Evariops.Http.Quic;

namespace Evariops.Http;

/// <summary>What this library adds to a server that is built: HTTP/3.</summary>
public static class QuicBuilderExtensions
{
    /// <summary>
    /// Serves HTTP/3 beside each address of <c>https://</c>, at the same one and with the same certificates, over UDP. The first response of each connection over TLS tells the client that it is there
    /// (<c>alt-svc</c>): that is how browsers come to it.
    /// </summary>
    /// <param name="builder">The server that is built.</param>
    /// <param name="announcedPort">The port that clients are told, when they do not reach the server by the one that it listens to: 443, for one that is behind a redirection of ports.</param>
    /// <returns>The builder.</returns>
    /// <remarks>To listen elsewhere, there is <see cref="ListenHttp3"/> instead: not both.</remarks>
    public static HttpServerBuilder UseHttp3(this HttpServerBuilder builder, int? announcedPort = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (announcedPort is { } port)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1, nameof(announcedPort));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort, nameof(announcedPort));
        }

        return builder.UseHttp3(static (address, offer, context) => new QuicEndpoint(address, offer, context), announcedPort);
    }

    /// <summary>
    /// Listens to addresses for HTTP/3 alone, over UDP. Browsers come to it once a response over TLS has told them where it is, by a field that is the handler's to add:
    /// <c>alt-svc: h3=":443"</c>. <see cref="UseHttp3"/> does it all, for one that is beside the others.
    /// </summary>
    /// <param name="builder">The server that is built.</param>
    /// <param name="urls">Where, as <see cref="HttpServerBuilder.Listen"/> takes it: <c>https://*:443</c>. The port of an address of <c>Listen</c> may be taken again, since that one is of TCP.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">One does not say where to listen, or is in clear.</exception>
    public static HttpServerBuilder ListenHttp3(this HttpServerBuilder builder, params string[] urls)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.ListenHttp3(urls, static (address, offer, context) => new QuicEndpoint(address, offer, context));
    }
}
