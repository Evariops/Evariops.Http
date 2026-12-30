using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Evariops.Http.Protocol;

namespace Evariops.Http.Hosting;

/// <summary>
/// A connection over a socket of .NET: what comes goes to the engine through a pipe, and what the engine writes leaves through another. Each has a
/// bound, past which the client waits, or the engine does. A request is served by the thread that received it, and its response is sent by the
/// thread that wrote it.
/// </summary>
internal sealed class SocketConnection : ByteConnection, IDuplexPipe
{
    private const int MostToSend = 64 * 1024;
    private const int LeastRoom = 2048;          // to receive into

    private static readonly PipeOptions s_received = Bounded(SocketListener.MostUnread), s_sent = Bounded(MostToSend);

    private static PipeOptions Bounded(int most) =>
        new(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline, pauseWriterThreshold: most, resumeWriterThreshold: most / 2, useSynchronizationContext: false);

    private readonly Socket _socket;
    private readonly Pipe _received, _sent = new(s_sent);
    private Task _receiving = Task.CompletedTask, _sending = Task.CompletedTask;

    // Who may write what comes: whoever receives it, but for the time that it waits for the client and has no memory in its hands
    private const int IsReceiving = 0, IsWaiting = 1, IsOver = 2;
    private int _writer;

    /// <summary>Where all connections put what nobody will read.</summary>
    private static readonly byte[] s_dropped = GC.AllocateUninitializedArray<byte>(64 * 1024, pinned: true);

    private SocketConnection(Socket socket, Pipe received, CancellationToken stopping)
        : base(received.Reader, stopping)
    {
        _socket = socket;
        _received = received;
        try
        {
            Peer = (IPEndPoint?)socket.RemoteEndPoint;
        }
        catch (SocketException)
        {
            // It has left already
        }
    }

    /// <summary>The connection of a socket that was accepted, and is its own from here on.</summary>
    public static SocketConnection Of(Socket socket, CancellationToken stopping) => new(socket, new Pipe(s_received), stopping);

    protected override IDuplexPipe Transport => this;

    protected override IPEndPoint? Peer { get; }

    private Departure _departure;

    public override CancellationToken ClientLeft => _departure.Token;

    /// <summary>What it has acknowledged, by what the kernel knows of the connection. That is Linux: elsewhere nobody knows, and a client has a time that goes by how much it is sent.</summary>
    private protected override long Taken
    {
        get
        {
            if (!OperatingSystem.IsLinux())
                return -1;
            const int Tcp = 6, Info = 11, BytesAcked = 120; // of a tcp_info (linux/tcp.h)
            Span<byte> info = stackalloc byte[BytesAcked + sizeof(long)];
            try
            {
                return _socket.GetRawSocketOption(Tcp, Info, info) == info.Length ? MemoryMarshal.Read<long>(info[BytesAcked..]) : -1;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return -1; // it is over
            }
        }
    }

    PipeReader IDuplexPipe.Input => _received.Reader;

    PipeWriter IDuplexPipe.Output => _sent.Writer;

    /// <summary>Receives and sends from here on. Called before the engine reads: what these two begin is known to them then.</summary>
    protected override void Begin()
    {
        try
        {
            _socket.NoDelay = true;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The client is gone already: receiving says so
        }

        _sending = SendAsync();
        _receiving = ReceiveAsync();
    }

    private async Task ReceiveAsync()
    {
        PipeWriter writer = _received.Writer;
        using var operation = new SocketOperation();
        try
        {
            while (true)
            {
                // A connection that waits for its client holds no memory for what will come
                if (Interlocked.CompareExchange(ref _writer, IsWaiting, IsReceiving) != IsReceiving)
                    break;
                SocketError error = await operation.ReceiveAsync(_socket, Memory<byte>.Empty).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref _writer, IsReceiving, IsWaiting) != IsWaiting)
                    break;
                if (error != SocketError.Success)
                    return;
                if (await operation.ReceiveAsync(_socket, writer.GetMemory(LeastRoom)).ConfigureAwait(false) != SocketError.Success || operation.BytesTransferred == 0)
                    return;
                writer.Advance(operation.BytesTransferred);
                if ((await writer.FlushAsync().ConfigureAwait(false)).IsCompleted)
                    break;
            }

            // Nobody reads any more: what still comes is dropped, until the client ends its side or the socket is closed
            await writer.CompleteAsync().ConfigureAwait(false);
            while (await operation.ReceiveAsync(_socket, s_dropped).ConfigureAwait(false) == SocketError.Success && operation.BytesTransferred > 0)
            {
            }
        }
        catch (ObjectDisposedException)
        {
            // The connection was cut
        }
        finally
        {
            _departure.Tell();
            await writer.CompleteAsync().ConfigureAwait(false); // however it ended: to the engine, its client has left
        }
    }

    private async Task SendAsync()
    {
        PipeReader reader = _sent.Reader;
        using var operation = new SocketOperation();
        try
        {
            while (true)
            {
                ReadResult read = await reader.ReadAsync().ConfigureAwait(false);
                if (!read.Buffer.IsEmpty && await operation.SendAsync(_socket, read.Buffer).ConfigureAwait(false) != SocketError.Success)
                    return;
                reader.AdvanceTo(read.Buffer.End);
                if (!read.IsCompleted)
                    continue;
                _socket.Shutdown(SocketShutdown.Send);
                return;
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The client is gone, or the connection was cut
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false); // the engine learns it when it flushes
        }
    }

    public override async Task EndAsync()
    {
        Enter(Phase.Ending);
        await _received.Reader.CompleteAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _writer, IsOver) == IsWaiting)
            await _received.Writer.CompleteAsync().ConfigureAwait(false); // the pipe keeps what came for as long as it has a writer: a client that says no more would have it kept
        await _sent.Writer.CompleteAsync().ConfigureAwait(false);
        await _sending.ConfigureAwait(false);
        if (ClientStillSends)
        {
            Enter(Phase.HasEnded);
            await _receiving.ConfigureAwait(false);
        }

        _socket.Dispose();
        await _receiving.ConfigureAwait(false);
    }

    protected override ValueTask DropAsync()
    {
        _socket.Dispose();
        return default;
    }

    /// <summary>What receives and what sends end by themselves, and the engine after them.</summary>
    protected internal override void Abort(string reason)
    {
        _socket.Close(0); // resets it: what was not sent is not
        _departure.Tell(); // what receives may be waiting for the engine
    }
}
