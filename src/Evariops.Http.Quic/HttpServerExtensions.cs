using System.Net;
using Evariops.Http.Quic;
using Evariops.Http.Tls;

namespace Evariops.Http;

/// <summary>What this library adds to a server: HTTP/3.</summary>
public static class HttpServerExtensions
{
    /// <summary>
    /// Adds an endpoint of HTTP/3, over UDP. Browsers come to it once a response over TLS has told them where it is, by a field that is the handler's to add:
    /// <c>alt-svc: h3=":443"</c>.
    /// </summary>
    /// <param name="server">The server.</param>
    /// <param name="address">Where to listen: the port of an endpoint of TLS may be taken again, since that one is of TCP.</param>
    /// <param name="tls">
    /// A certificate, whose profile clients are to have (<see cref="TlsProfile"/>); or one for each profile, and then a client that has the strict one gets it, and the others
    /// the other. The versions of HTTP that they offer are those of other endpoints, and not of this one.
    /// </param>
    /// <returns>The server.</returns>
    /// <exception cref="ArgumentException">There is no certificate, or two are of one profile.</exception>
    public static HttpServer ListenHttp3(this HttpServer server, IPEndPoint address, params TlsCertificate[] tls)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(tls);
        TlsOffer offer = TlsOffer.Of(tls, "h3"u8.ToArray());
        return server.Listen(address, offer, (options, stopping, failed) => new QuicEndpoint(address, offer, options.Backlog, stopping, failed));
    }
}
