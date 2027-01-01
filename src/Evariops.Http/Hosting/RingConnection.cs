using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Hosting;

/// <summary>A connection on io_uring: its requests are served by the ring that received them, which sends their responses, or by the thread pool when handlers may block.</summary>
internal sealed class RingConnection(IRingConnection connection, bool handlersMayBlock, CancellationToken stopping) : ByteConnection(connection.Input, stopping), ITakesPieces
{
    protected override IDuplexPipe Transport => connection;

    protected override IPEndPoint? Peer => connection.RemoteAddress;

    public override CancellationToken ClientLeft => connection.Closed;

    /// <summary>What it has acknowledged, by what the kernel knows of the connection.</summary>
    private protected override long Taken => connection.BytesAcknowledged ?? -1;

    /// <summary>What came from it, by what the kernel knows too.</summary>
    private protected override long Come => connection.BytesReceived ?? -1;

    internal override IRingConnection? ServingRing => handlersMayBlock ? null : connection;

    internal override IRingConnection? OnRing => connection;

    internal override long CameBefore => connection.CameBefore;

    internal override ITakesPieces? PiecesTo(PipeWriter output) => ReferenceEquals(output, connection.Output) ? this : base.PiecesTo(output);

    int ITakesPieces.Worth => 16 * 1024; // it copies nothing, but what is shorter costs less to copy than to wait for: it leaves with what else there is

    bool ITakesPieces.ReadsLater => true;

    int ITakesPieces.AtOnce => int.MaxValue;

    ValueTask<FlushResult> ITakesPieces.SendAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces) => connection.WriteLentAsync(pieces);

    ValueTask<FlushResult> ITakesPieces.SendAsync(PooledBuffer bytes) => connection.WriteLentAsync(bytes.WrittenMemory);

    public override async Task EndAsync()
    {
        Enter(Phase.Ending);
        await using (connection.ConfigureAwait(false))
        {
            if (ClientStillSends)
            {
                connection.EndSending();
                Enter(Phase.HasEnded);
                await DropRestAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>What still comes is nobody's, until the client ends its side: closed on it, the connection would be reset, and the client might not have read its last response.</summary>
    private async ValueTask DropRestAsync()
    {
        try
        {
            while (await connection.Input.ReadAsync().ConfigureAwait(false) is { IsCompleted: false } read)
                connection.Input.AdvanceTo(read.Buffer.End);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
            // It was cut, by one side or the other
        }
    }

    protected override ValueTask DropAsync() => connection.DisposeAsync();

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
