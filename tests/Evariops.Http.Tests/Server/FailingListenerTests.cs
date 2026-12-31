using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Server;

/// <summary>What carries the connections of a server fails, which is nobody's doing among its clients: it is told of, and the rest is done all the same.</summary>
public sealed class FailingListenerTests : IDisposable
{
    private readonly TestIdentity _identity = new();
    private readonly Logbook _book = new();
    private readonly InvalidOperationException _fault = new("on purpose"), _other = new("on purpose too");

    public void Dispose() => _identity.Dispose();

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private sealed class Listener(params ServerConnection[] connections) : ServerListener
    {
        private readonly Queue<ServerConnection> _connections = new(connections);
        private readonly TaskCompletionSource<ServerConnection?> _none = new();

        public Exception? FailsToAccept { get; init; }

        public Exception? FailsToUnbind { get; init; }

        public Task Ends { get; init; } = Task.CompletedTask;

        public bool IsDisposed { get; private set; }

        public override IPEndPoint Address { get; } = new(IPAddress.Loopback, 1);

        public override ValueTask<ServerConnection?> AcceptAsync() =>
            _connections.TryDequeue(out ServerConnection? next) ? new(next) : FailsToAccept is null ? new(_none.Task) : ValueTask.FromException<ServerConnection?>(FailsToAccept);

        public override ValueTask UnbindAsync()
        {
            _none.TrySetResult(null);
            return FailsToUnbind is null ? default : throw FailsToUnbind;
        }

        public override ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return new(Ends);
        }
    }

    /// <summary>One that is served for as long as the server runs, and cannot be ended before.</summary>
    private sealed class Connection(Exception? failsToEnd = null) : ServerConnection(default(CancellationToken))
    {
        private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IPEndPoint? Peer => null;

        public override Task ServeAsync(Router router, TlsOffer? tls, bool isHttp2) => _over.Task;

        public override Task EndAsync() => Task.CompletedTask;

        protected override ValueTask DropAsync() => failsToEnd is null ? default : ValueTask.FromException(failsToEnd);

        protected internal override void Abort(string reason) => _over.TrySetResult();
    }

    private HttpServer NewServer(params Func<ServerListener>[] listeners)
    {
        var server = new HttpServer(new HttpServerOptions { Logger = _book, Cryptography = UnderTest.Cryptography, Limits = new() { MaxConcurrentConnections = 1 }, ShutdownTimeout = TimeSpan.FromMilliseconds(100) });
        var offer = new TlsOffer(_identity.Exchanges, [_identity.Server], ["h3"u8.ToArray()], UnderTest.Cryptography);
        foreach (Func<ServerListener> listener in listeners)
            server.Listen(new IPEndPoint(IPAddress.Loopback, 0), offer, _ => listener());
        return server;
    }

    private static ServerListener Taken() => throw new SocketException((int)SocketError.AddressAlreadyInUse);

    /// <summary>Whoever starts it is to know why it does not, and not what went wrong as it gave its other addresses back.</summary>
    [Fact]
    public async Task A_server_that_cannot_start_says_why_and_leaves_every_address()
    {
        Listener first = new() { Ends = Task.FromException(_fault) }, second = new();
        await using HttpServer server = NewServer(() => first, () => second, Taken);
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(server.Start).SocketErrorCode);
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
        Assert.Same(_fault, Assert.Single(_book.Failures).Exception);
    }

    [Fact]
    public async Task An_address_that_is_not_given_back_is_told_of()
    {
        Listener first = new() { Ends = new TaskCompletionSource().Task }, second = new();
        await using HttpServer server = NewServer(() => first, () => second, Taken);
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(server.Start).SocketErrorCode);
        Assert.True(second.IsDisposed);
        Assert.Contains("127.0.0.1:1", Assert.IsType<TimeoutException>(Assert.Single(_book.Failures).Exception).Message, StringComparison.Ordinal);
    }

    /// <summary>One connection is all that this server takes.</summary>
    [Fact]
    public async Task Those_that_are_too_many_and_cannot_be_ended_are_told_of()
    {
        await using HttpServer server = NewServer(() => new Listener(new Connection(), new Connection(_fault), new Connection(_other)));
        server.Start();
        for (int i = 0; i < 2000 && _book.Failures.Length < 2; i++)
            await Task.Delay(5, Cancelled);
        Assert.Equal([_fault, _other], _book.Failures.Select(static l => l.Exception));
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task A_server_stops_whatever_its_listeners_do()
    {
        Listener first = new() { FailsToAccept = _fault, FailsToUnbind = _other }, second = new();
        await using HttpServer server = NewServer(() => first, () => second);
        server.Start();
        await server.StopAsync(Cancelled).WaitAsync(TimeSpan.FromSeconds(10), Cancelled);
        Assert.True(first.IsDisposed);
        Assert.True(second.IsDisposed);
        Assert.Equal([_fault.Message, _other.Message], _book.Failures.Select(static l => l.Exception!.Message).Order());
        Assert.Single(_book.Named(17)); // it has stopped
    }
}
