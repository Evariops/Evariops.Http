using Evariops.Http;
using Evariops.Http.Hosting;
using Evariops.Http.Kestrel;
using Evariops.Http.Tls;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Microsoft.AspNetCore.Hosting;

/// <summary>Evariops.Http for the endpoints of Kestrel, in the place of its own HTTP.</summary>
public static class EngineListenOptionsExtensions
{
    /// <summary>
    /// Serves this endpoint with Evariops.Http: Kestrel listens, accepts, counts its connections and stops them, and hands each of them over through
    /// its documented extension point, the connection delegate of an endpoint.
    /// </summary>
    /// <param name="endpoint">The endpoint. In clear, its protocols say whether it speaks HTTP/1.1, or HTTP/2 alone.</param>
    /// <param name="router">What serves the requests.</param>
    /// <param name="tls">For an endpoint over TLS: its certificate, and the protocols it offers. Not to be used with Kestrel's own <c>UseHttps</c>.</param>
    public static void UseEngine(this ListenOptions endpoint, Router router, TlsContext? tls = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(router);
        bool isHttp2 = (endpoint.Protocols & HttpProtocols.Http1) == 0;
        endpoint.Run(connection =>
        {
            var watch = new KestrelWatch(connection);
            return tls is null
                ? HttpEngine.ServeAsync(connection.Transport, router, watch, isHttp2)
                : HttpEngine.ServeAsync(connection.Transport, router, watch, tls);
        });
    }
}
