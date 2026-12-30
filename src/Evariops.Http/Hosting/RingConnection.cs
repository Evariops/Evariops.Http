using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Hosting;

/// <summary>A connection on io_uring: its requests are served by the ring that received them, which sends their responses, or by the thread pool when handlers may block.</summary>
internal sealed class RingConnection(IRingConnection connection, bool handlersMayBlock, CancellationToken stopping) : ByteConnection(connection.Input, stopping)
{
    protected override IDuplexPipe Transport => connection;

    protected override IPEndPoint? Peer => connection.RemoteAddress;

    public override CancellationToken ClientLeft => connection.Closed;

    /// <summary>What it has acknowledged, by what the kernel knows of the connection.</summary>
    private protected override long Taken => connection.BytesAcknowledged ?? -1;

    internal override IRingConnection? ServingRing => handlersMayBlock ? null : connection;

    public override Task EndAsync()
    {
        Enter(Phase.Ending);
        if (ClientStillSends)
        {
            connection.EndSending(); // what still comes is dropped by the ring, until the client ends its side
            Enter(Phase.HasEnded);
        }

        return connection.DisposeAsync().AsTask();
    }

    public override void Refuse() => _ = connection.DisposeAsync().AsTask();

    protected internal override void Abort(string reason) => connection.Abort(reason);
}

/// <summary>An address listened to by io_uring.</summary>
internal sealed class RingListener(IRingListener listener, bool handlersMayBlock, CancellationToken stopping) : ServerListener
{
    public override IPEndPoint Address { get; } = listener.Address;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ServerConnection?> AcceptAsync() =>
        await listener.AcceptAsync().ConfigureAwait(false) is { } connection ? new RingConnection(connection, handlersMayBlock, stopping) : null;

    public override ValueTask UnbindAsync() => listener.UnbindAsync();

    public override ValueTask DisposeAsync() => listener.DisposeAsync();
}
