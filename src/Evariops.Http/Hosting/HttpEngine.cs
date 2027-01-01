using System.IO.Pipelines;
using Evariops.Http.Http1;
using Evariops.Http.Http2;
using Evariops.Http.Protocol;
using Evariops.Http.Tls;

namespace Evariops.Http.Hosting;

/// <summary>
/// HTTP/1.1, HTTP/2 and WebSockets over the bytes of a connection, wherever they come from. <see cref="HttpServer"/> serves its own so; another host
/// may do the same with the connections of a transport of its own: it listens, accepts and ends them, and this serves each until it is over.
/// </summary>
public static class HttpEngine
{
    private static readonly TimeSpan s_forHandshake = TimeSpan.FromSeconds(10);

    static HttpEngine() => Clock.Start();

    /// <summary>Serves a connection in clear, until it is over.</summary>
    /// <param name="transport">The bytes of the connection. The host ends it once this has.</param>
    /// <param name="router">What serves its requests.</param>
    /// <param name="watch">The watch of this connection.</param>
    /// <param name="isHttp2">Whether the client speaks HTTP/2, and nothing else. Otherwise it speaks HTTP/1.1, or HTTP/2 if that is how it begins.</param>
    public static Task ServeAsync(IDuplexPipe transport, Router router, ConnectionWatch watch, bool isHttp2)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(watch);
        router.Close();
        return Serve(transport, router, watch, isHttp2, mayBeHttp2: true);
    }

    /// <summary>Serves a connection over TLS, until it is over. The client and the server agree on a key exchange, and on the version of HTTP.</summary>
    /// <param name="transport">The bytes of the connection. The host ends it once this has.</param>
    /// <param name="router">What serves its requests.</param>
    /// <param name="watch">The watch of this connection.</param>
    /// <param name="certificates">Who the server is, as <see cref="HttpServerBuilder.UseCertificate(TlsCertificate[])"/> takes them. The host renews them (<see cref="TlsCertificate.Renew"/>).</param>
    /// <param name="keyExchanges">Those that clients may have, as <see cref="HttpServerBuilder.UseKeyExchanges"/> takes them.</param>
    /// <param name="cryptography">By whose algorithms, or null: those of the system.</param>
    /// <param name="offersHttp2">Whether clients may choose HTTP/2 as well as HTTP/1.1.</param>
    /// <exception cref="ArgumentException">There is no key exchange or no certificate, or one that no client would get.</exception>
    /// <exception cref="PlatformNotSupportedException">A key exchange is not to be had here (<see cref="TlsCryptography.Supports"/>).</exception>
    public static Task ServeAsync(IDuplexPipe transport, Router router, ConnectionWatch watch, IReadOnlyList<TlsCertificate> certificates, TlsKeyExchanges keyExchanges = TlsKeyExchanges.PostQuantum, TlsCryptography? cryptography = null, bool offersHttp2 = true)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(watch);
        router.Close();
        TlsOffer offer = TlsOffer.Of(keyExchanges, certificates, cryptography ?? TlsCryptography.OfSystem, TlsOffer.Http(offersHttp2));
        offer.ThrowUnlessSupported();
        return ServeTls(transport, router, watch, offer);
    }

    internal static async Task ServeTls(IDuplexPipe transport, Router router, ConnectionWatch watch, TlsOffer offer)
    {
        watch.IsTls = true;
        using var late = new CancellationTokenSource(s_forHandshake);
        TlsPipe? tls;
        await using (late.Token.UnsafeRegister(static w => ((ConnectionWatch)w!).Cut(CutReasons.LongHandshake), watch))
        {
            try
            {
                tls = await TlsPipe.AcceptAsync(transport, offer, refused: why => watch.Observer.HandshakeFailed(why, watch.Client)).ConfigureAwait(false);
            }
            catch (Exception e) when (IsEnd(e))
            {
                return;
            }
        }

        if (tls is null)
            return;
        try
        {
            await Serve(tls, router, watch, tls.Protocol.AsSpan().SequenceEqual("h2"u8), mayBeHttp2: false).ConfigureAwait(false); // over TLS it says so beforehand (RFC 9113, 3.2)
        }
        finally
        {
            await tls.EndAsync().ConfigureAwait(false);
        }
    }

    private static Task Serve(IDuplexPipe transport, Router router, ConnectionWatch watch, bool isHttp2, bool mayBeHttp2)
    {
        PipeReader input = transport.Input;
        PipeWriter output = transport.Output;
        watch.Begins();
        return isHttp2 ? new Http2Connection(input, output, router, watch).RunAsync() : new Http1Connection(input, output, router, watch, mayBeHttp2).RunAsync();
    }

    /// <summary>The client is gone: that is how most connections end.</summary>
    internal static bool IsEnd(Exception e) => e is IOException or OperationCanceledException;
}
