using System.Net;
using Evariops.Http.Quic;
using Evariops.Http.Tls;

namespace Evariops.Http;

/// <summary>What this library adds to a server: HTTP/3.</summary>
public static class HttpServerExtensions
{
    /// <summary>
    /// Serves HTTP/3 beside each endpoint of TLS, at the same address and with its certificates, over UDP. The first response of each connection over TLS tells the client that it is there
    /// (<c>alt-svc</c>): that is how browsers come to it.
    /// </summary>
    /// <param name="server">The server. Its endpoints of TLS may be added before this or after.</param>
    /// <param name="announcedPort">The port that clients are told, when they do not reach the server by the one that it listens to: 443, for one that is behind a redirection of ports.</param>
    /// <returns>The server.</returns>
    /// <remarks>To listen elsewhere, or with other certificates, there is <see cref="ListenHttp3"/> instead: not both.</remarks>
    public static HttpServer UseHttp3(this HttpServer server, int? announcedPort = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (announcedPort is { } port)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(port, 1, nameof(announcedPort));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort, nameof(announcedPort));
        }

        return server.UseHttp3(static (address, offer, context) => new QuicEndpoint(address, offer, context), announcedPort);
    }

    /// <summary>
    /// Adds an endpoint of HTTP/3 alone, over UDP. Browsers come to it once a response over TLS has told them where it is, by a field that is the handler's to add:
    /// <c>alt-svc: h3=":443"</c>. <see cref="UseHttp3"/> does it all, for one that is beside the others.
    /// </summary>
    /// <param name="server">The server.</param>
    /// <param name="address">Where to listen: the port of an endpoint of TLS may be taken again, since that one is of TCP.</param>
    /// <param name="keyExchanges">Those that clients may have, as <see cref="HttpServer.Listen(IPEndPoint, TlsKeyExchanges, TlsCertificate[])"/> takes them.</param>
    /// <param name="certificates">Who the server is, as the same takes them. The versions of HTTP that they offer are those of other endpoints, and not of this one.</param>
    /// <returns>The server.</returns>
    /// <exception cref="ArgumentException">There is no key exchange or no certificate, or one that no client would get.</exception>
    public static HttpServer ListenHttp3(this HttpServer server, IPEndPoint address, TlsKeyExchanges keyExchanges, params TlsCertificate[] certificates)
    {
        ArgumentNullException.ThrowIfNull(server);
        TlsOffer offer = TlsOffer.Of(keyExchanges, certificates, server.Cryptography, "h3"u8.ToArray());
        return server.Listen(address, offer, context => new QuicEndpoint(address, offer, context));
    }
}
