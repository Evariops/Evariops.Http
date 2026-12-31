using System.Buffers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace Evariops.Http.Hosting;

/// <summary>
/// One side of a socket, received from or sent to again and again without an allocation. How it went is told and not thrown: a client that leaves in
/// the middle is nothing exceptional.
/// </summary>
internal sealed class SocketOperation : SocketAsyncEventArgs, IValueTaskSource<SocketError>
{
    private ManualResetValueTaskSourceCore<SocketError> _core; // whoever waits goes on at once, on the thread pool's thread that completed it
    private List<ArraySegment<byte>>? _pieces;

    /// <summary>Whoever waits brings no context of its own: none is captured.</summary>
    public SocketOperation()
        : base(unsafeSuppressExecutionContextFlow: true)
    {
    }

    /// <summary>Receives into this memory, <see cref="SocketAsyncEventArgs.BytesTransferred"/> bytes. Into none: waits until there is something to receive.</summary>
    public ValueTask<SocketError> ReceiveAsync(Socket socket, Memory<byte> into)
    {
        _core.Reset();
        SetBuffer(into);
        return socket.ReceiveAsync(this) ? new ValueTask<SocketError>(this, _core.Version) : new ValueTask<SocketError>(SocketError);
    }

    /// <summary>Sends all of these bytes, and others <paramref name="behind"/> them, in one call to the kernel whatever the pieces they lie in.</summary>
    public ValueTask<SocketError> SendAsync(Socket socket, in ReadOnlySequence<byte> bytes, List<ArraySegment<byte>>? behind = null)
    {
        _core.Reset();
        if (bytes.IsSingleSegment && behind is null)
        {
            SetBuffer(MemoryMarshal.AsMemory(bytes.First));
        }
        else
        {
            SetBuffer(null, 0, 0);
            List<ArraySegment<byte>> pieces = _pieces ??= [];
            foreach (ReadOnlyMemory<byte> piece in bytes)
            {
                if (!MemoryMarshal.TryGetArray(piece, out ArraySegment<byte> array))
                    throw new InvalidOperationException("The bytes to send are not in arrays.");
                pieces.Add(array);
            }

            if (behind is not null)
                pieces.AddRange(behind);
            BufferList = pieces;
        }

        if (socket.SendAsync(this))
            return new ValueTask<SocketError>(this, _core.Version);
        Forget();
        return new ValueTask<SocketError>(SocketError);
    }

    /// <summary>The pieces that were sent are the pool's again.</summary>
    private void Forget()
    {
        if (BufferList is null)
            return;
        BufferList = null;
        _pieces!.Clear();
    }

    protected override void OnCompleted(SocketAsyncEventArgs e)
    {
        Forget();
        _core.SetResult(SocketError);
    }

    SocketError IValueTaskSource<SocketError>.GetResult(short token) => _core.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource<SocketError>.GetStatus(short token) => _core.GetStatus(token);
    void IValueTaskSource<SocketError>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
