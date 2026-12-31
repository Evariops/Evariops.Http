using System.IO.Pipelines;
using System.Net;

namespace Evariops.Http.Hosting;

/// <summary>What <see cref="HttpServer.CreateClient"/> asks by: .NET's own HTTP client, whose connections go to the server by memory.</summary>
internal sealed class MemoryClient : DelegatingHandler
{
    private readonly CookieContainer _cookies = new();

    public MemoryClient(Router router, HttpServerOptions options)
    {
        var observer = new Observer(options, isTls: false);
        InnerHandler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) => new ValueTask<Stream>(Connection.Serve(router, options, observer)),
            AllowAutoRedirect = false,
            UseCookies = false, // the ones that it would keep in clear are not those that a browser does
            UseProxy = false,
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var place = new UriBuilder(request.RequestUri!) { Scheme = Uri.UriSchemeHttps, Port = -1 }; // a browser trusts this machine as if there was TLS
        string mine = _cookies.GetCookieHeader(place.Uri);
        if (mine.Length > 0 && !request.Headers.Contains("Cookie"))
            request.Headers.Add("Cookie", mine);
        HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? given))
        {
            foreach (string one in given)
                _cookies.SetCookies(place.Uri, one);
        }

        return response;
    }

    /// <summary>A connection of it, as the engine has them.</summary>
    private sealed class Connection : ConnectionWatch, IDuplexPipe
    {
        private readonly Pipe _sent, _answered;
        private readonly CancellationTokenSource _left = new();

        private Connection(Pipe sent, Pipe answered)
            : base(sent.Reader, stopping: default) => (_sent, _answered) = (sent, answered);

        public PipeReader Input => _sent.Reader;

        public PipeWriter Output => _answered.Writer;

        public override IPEndPoint Client { get; } = new(IPAddress.Loopback, 0);

        public override CancellationToken ClientLeft => _left.Token;

        /// <summary>Begins to serve one. Gives what its client reads and writes.</summary>
        public static Stream Serve(Router router, HttpServerOptions options, Observer observer)
        {
            var one = new Connection(new Pipe(), new Pipe()) { Limits = options.Limits, CompressesResponses = options.CompressesResponses, Observer = observer };
            _ = Task.Run(() => one.ServeAsync(router));
            return new ClientStream(one);
        }

        private async Task ServeAsync(Router router)
        {
            Exception? why = null;
            try
            {
                await HttpEngine.ServeAsync(this, router, this, isHttp2: false).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                why = e;
                if (e != Told)
                    Observer.Tell(e, null, Client);
            }

            await _answered.Writer.CompleteAsync(why is null ? null : new IOException("The server has cut the connection.", why)).ConfigureAwait(false);
            await _sent.Reader.CompleteAsync().ConfigureAwait(false);
        }

        protected internal override void Abort(string reason)
        {
            _answered.Writer.CancelPendingFlush();
            _answered.Writer.Complete(new IOException($"The server has cut the connection: {reason}."));
            _sent.Reader.CancelPendingRead();
        }

        private void Leave()
        {
            _left.Cancel();
            _sent.Writer.Complete();
            _answered.Reader.Complete();
        }

        private sealed class ClientStream(Connection connection) : Stream
        {
            private readonly Stream _reads = connection._answered.Reader.AsStream(leaveOpen: true), _writes = connection._sent.Writer.AsStream(leaveOpen: true);
            private int _isDisposed;

            public override bool CanRead => true;

            public override bool CanWrite => true;

            public override bool CanSeek => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reads.ReadAsync(buffer, cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => _reads.Read(buffer, offset, count);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _writes.WriteAsync(buffer, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count) => _writes.Write(buffer, offset, count);

            public override Task FlushAsync(CancellationToken cancellationToken) => _writes.FlushAsync(cancellationToken);

            public override void Flush() => _writes.Flush();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _isDisposed, 1) == 0)
                    connection.Leave();
                base.Dispose(disposing);
            }
        }
    }
}
