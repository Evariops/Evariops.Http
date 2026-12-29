using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Http3;
using Evariops.Http.Tls;

namespace Evariops.Http.Hosting;

/// <summary>
/// An address where QUIC is listened to, by .NET's own: it needs a native library, libmsquic, that .NET does not bring. It is here for a time, until QUIC
/// is ours (docs/scope.md).
/// </summary>
internal sealed class QuicEndpoint : ServerListener
{
    // As HTTP/2 tells its clients: what one may send before it is read, on a stream and on all of them together. Powers of two
    private const int StreamWindow = 512 * 1024, ConnectionWindow = 1024 * 1024;

    private static readonly TimeSpan s_forHandshake = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_forAnything = TimeSpan.FromSeconds(135); // more than an engine waits for a request

    private readonly QuicListener _listener;
    private readonly CancellationToken _stopping;

    /// <exception cref="PlatformNotSupportedException">libmsquic is missing.</exception>
    public QuicEndpoint(IPEndPoint address, int backlog, TlsCertificate tls, CancellationToken stopping)
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("HTTP/3 needs QUIC, that .NET has from the native library libmsquic: it is not installed here.");
        _stopping = stopping;
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPemFile(tls.CertificateFile); // the first is that of the server, and the others vouch for it
        var ours = new QuicServerConnectionOptions
        {
            DefaultStreamErrorCode = (long)Http3Error.RequestCancelled,
            DefaultCloseErrorCode = (long)Http3Error.None,
            HandshakeTimeout = s_forHandshake,
            IdleTimeout = s_forAnything,
            MaxInboundBidirectionalStreams = Http3Connection.MostRequests,
            MaxInboundUnidirectionalStreams = Http3Connection.MostOthers,
            InitialReceiveWindowSizes = new QuicReceiveWindowSizes
            {
                Connection = ConnectionWindow,
                LocallyInitiatedBidirectionalStream = StreamWindow,
                RemotelyInitiatedBidirectionalStream = StreamWindow,
                UnidirectionalStream = 64 * 1024,
            },
            ServerAuthenticationOptions = new SslServerAuthenticationOptions
            {
                ApplicationProtocols = [SslApplicationProtocol.Http3],
                ServerCertificateContext = SslStreamCertificateContext.Create(X509Certificate2.CreateFromPemFile(tls.CertificateFile, tls.KeyFile), certificates, offline: true),
            },
        };
        ValueTask<QuicListener> listening = QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = address,
            ListenBacklog = backlog,
            ApplicationProtocols = [SslApplicationProtocol.Http3],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(ours),
        }, CancellationToken.None);
        _listener = listening.IsCompleted ? listening.Result : listening.AsTask().GetAwaiter().GetResult();
        Address = _listener.LocalEndPoint;
    }

    public override IPEndPoint Address { get; }

    /// <summary>Those whose handshake is over. One that fails is its client's doing, and the next is waited for.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ServerConnection?> AcceptAsync()
    {
        while (true)
        {
            try
            {
                return new QuicServerConnection(await _listener.AcceptConnectionAsync().ConfigureAwait(false), _stopping);
            }
            catch (Exception e) when (e is ObjectDisposedException or QuicException { QuicError: QuicError.OperationAborted })
            {
                return null;
            }
            catch (Exception)
            {
                // Its handshake: it was no client of ours, gave up, or took too long
            }
        }
    }

    public override ValueTask UnbindAsync() => _listener.DisposeAsync();

    public override ValueTask DisposeAsync() => _listener.DisposeAsync();
}

/// <summary>A connection of .NET's QUIC.</summary>
internal sealed class QuicServerConnection(QuicConnection connection, CancellationToken stopping) : ServerConnection(stopping), IQuicConnection
{
    private sealed class Stream(QuicStream stream) : IQuicStream
    {
        public long Id => stream.Id;

        public bool IsBidirectional { get; } = stream.Type == QuicStreamType.Bidirectional;

        public bool IsEnded => stream.ReadsClosed.IsCompletedSuccessfully;

        public ValueTask<int> ReadAsync(Memory<byte> into) => stream.ReadAsync(into);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool isLast) => stream.WriteAsync(bytes, isLast);

        public void AbortRead(long error) => Abort(QuicAbortDirection.Read, error);

        public void AbortWrite(long error) => Abort(QuicAbortDirection.Write, error);

        private void Abort(QuicAbortDirection direction, long error)
        {
            try
            {
                stream.Abort(direction, error);
            }
            catch (ObjectDisposedException)
            {
                // It has ended meanwhile
            }
        }

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }

    public override Task ServeAsync(Router router, TlsCertificate? tls, bool isHttp2) => new Http3Connection(this, router, this).RunAsync();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IQuicStream?> AcceptAsync()
    {
        try
        {
            return new Stream(await connection.AcceptInboundStreamAsync().ConfigureAwait(false));
        }
        catch (Exception e) when (e is QuicException or ObjectDisposedException)
        {
            return null;
        }
    }

    public async ValueTask<IQuicStream> OpenAsync() => new Stream(await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional).ConfigureAwait(false));

    public ValueTask CloseAsync(long error) => connection.CloseAsync(error);

    public override async Task EndAsync()
    {
        Enter(Phase.Ending);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    public override void Refuse() => _ = CloseQuietlyAsync(Http3Error.ExcessiveLoad);

    protected internal override void Abort(string reason) => _ = CloseQuietlyAsync(Http3Error.InternalError);

    private async Task CloseQuietlyAsync(Http3Error error)
    {
        try
        {
            await connection.CloseAsync((long)error).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // It is over already
        }
    }
}
