using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;

namespace Evariops.Http.Hosting;

/// <summary>
/// A connection over a socket of .NET: what comes goes to the engine through a pipe, and what the engine writes leaves through another. Each has a
/// bound, past which the client waits, or the engine does. A request is served by the thread that received it, and its response is sent by the
/// thread that wrote it.
/// </summary>
internal sealed class SocketConnection : ConnectionWatch, IDuplexPipe
{
    private const int MostReceived = 256 * 1024; // and not read yet
    private const int MostToSend = 64 * 1024;
    private const int LeastRoom = 2048;          // to receive into
    private const int ForLastBytes = 60;         // seconds, for a client to take the end of the last response
    private const int ForItsEnd = 5;             // and then to end its side

    private static readonly PipeOptions s_received = Bounded(MostReceived), s_sent = Bounded(MostToSend);

    private static PipeOptions Bounded(int most) =>
        new(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline, pauseWriterThreshold: most, resumeWriterThreshold: most / 2, useSynchronizationContext: false);

    private enum Phase
    {
        Served,
        Ending,    // the engine has done with it, and its last bytes leave
        HasEnded,  // they have, and the client is to end its side
    }

    private readonly Socket _socket;
    private readonly Pipe _received, _sent = new(s_sent);
    private Task _receiving = Task.CompletedTask, _sending = Task.CompletedTask;
    private volatile Phase _phase;
    private Phase _seen; // these two are the timer's
    private int _seconds;

    private SocketConnection(Socket socket, Pipe received, CancellationToken stopping)
        : base(received.Reader, stopping)
    {
        _socket = socket;
        _received = received;
    }

    /// <summary>The connection of a socket that was accepted, and is its own from here on.</summary>
    public static SocketConnection Of(Socket socket, CancellationToken stopping) => new(socket, new Pipe(s_received), stopping);

    PipeReader IDuplexPipe.Input => _received.Reader;

    PipeWriter IDuplexPipe.Output => _sent.Writer;

    /// <summary>Receives and sends from here on. Called before the engine reads: what these two begin is known to them then.</summary>
    public void Begin()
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
                if (await operation.ReceiveAsync(_socket, Memory<byte>.Empty).ConfigureAwait(false) != SocketError.Success)
                    return;
                if (await operation.ReceiveAsync(_socket, writer.GetMemory(LeastRoom)).ConfigureAwait(false) != SocketError.Success || operation.BytesTransferred == 0)
                    return;
                writer.Advance(operation.BytesTransferred);
                if ((await writer.FlushAsync().ConfigureAwait(false)).IsCompleted)
                    break;
            }

            // Nobody reads any more: what still comes is dropped, until the client ends its side or the socket is closed
            await writer.CompleteAsync().ConfigureAwait(false);
            byte[] dropped = ArrayPool<byte>.Shared.Rent(16 * 1024);
            while (await operation.ReceiveAsync(_socket, dropped).ConfigureAwait(false) == SocketError.Success && operation.BytesTransferred > 0)
            {
            }

            ArrayPool<byte>.Shared.Return(dropped);
        }
        catch (ObjectDisposedException)
        {
            // The connection was cut
        }
        finally
        {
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

    /// <summary>The engine has done with the connection: what it wrote leaves, then the connection ends.</summary>
    public async Task EndAsync()
    {
        _phase = Phase.Ending;
        await _received.Reader.CompleteAsync().ConfigureAwait(false);
        await _sent.Writer.CompleteAsync().ConfigureAwait(false);
        await _sending.ConfigureAwait(false);
        if (ClientStillSends)
        {
            _phase = Phase.HasEnded;
            await _receiving.ConfigureAwait(false);
        }

        _socket.Dispose();
        await _receiving.ConfigureAwait(false);
    }

    /// <summary>Once a second, by the server's timer.</summary>
    public void Tick()
    {
        Phase phase = _phase;
        if (phase == Phase.Served)
        {
            Look();
            return;
        }

        if (phase != _seen)
        {
            _seen = phase;
            _seconds = 0;
        }

        if (++_seconds > (phase == Phase.Ending ? ForLastBytes : ForItsEnd))
            Cut();
    }

    /// <summary>What receives and what sends end by themselves, and the engine after them.</summary>
    protected internal override void Abort(string reason) => Cut();

    private void Cut() => _socket.Close(0); // resets it: what was not sent is not
}
