using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Hosting;

/// <summary>
/// What the engine writes to over a socket of .NET: a pipe, which <see cref="SendAsync(Socket, PipeReader)"/> sends from. A large body does not go through it: it is lent to that one, which sends it from where it is, behind
/// what is in the pipe and with it.
/// </summary>
/// <param name="pipe">Where what is not lent goes.</param>
/// <param name="mostAtOnce">The bytes of one call to the kernel at the most, or 0: as many as the system is to be given.</param>
internal sealed class SocketWriter(PipeWriter pipe, int mostAtOnce = 0) : PipeWriter, ITakesPieces
{
    private const long Nothing = -1;

    /// <summary>
    /// Linux takes what it has room for, and the rest as the client takes that. Windows takes all of what it is given as soon as it has any room, be that many megabytes, and holds them for a client that may read nothing: it is
    /// given so much, and more once it has room again.
    /// </summary>
    private readonly int _mostAtOnce = mostAtOnce > 0 ? mostAtOnce : OperatingSystem.IsWindows() ? SocketListener.MostUnsent : int.MaxValue;

    private List<ArraySegment<byte>>? _some; // of what is lent: what goes at once

    private readonly List<ArraySegment<byte>> _lent = [];
    private readonly Signal _isBack = new();
    private long _written;            // to the pipe
    private long _lentBehind = Nothing; // so many bytes of the pipe: whoever puts this back has what is lent, or gives it back
    private volatile bool _isOver;    // nothing is sent any more

    public override Memory<byte> GetMemory(int sizeHint = 0) => pipe.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => pipe.GetSpan(sizeHint);

    public override void Advance(int bytes)
    {
        pipe.Advance(bytes);
        _written += bytes;
    }

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes => pipe.UnflushedBytes;

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => pipe.FlushAsync(cancellationToken);

    public override void CancelPendingFlush() => pipe.CancelPendingFlush();

    public override void Complete(Exception? exception = null) => pipe.Complete(exception);

    public override ValueTask CompleteAsync(Exception? exception = null) => pipe.CompleteAsync(exception);

    public int Worth => 64 * 1024;

    public bool ReadsLater => true;

    public int AtOnce => int.MaxValue;

    public ValueTask<FlushResult> SendAsync(PooledBuffer bytes)
    {
        ReadOnlyMemory<byte> all = bytes.WrittenMemory;
        return SendAsync(new ReadOnlySpan<ReadOnlyMemory<byte>>(in all));
    }

    public ValueTask<FlushResult> SendAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces)
    {
        if (!TryLend(pieces))
        {
            foreach (ReadOnlyMemory<byte> piece in pieces)
                this.Write(piece.Span);
            return pipe.FlushAsync();
        }

        if (pipe.UnflushedBytes == 0)
        {
            this.Write(_lent[0].AsSpan(0, 1)); // a pipe that has nothing new wakes nobody
            _lent[0] = _lent[0][1..];
        }

        ValueTask back = _isBack.Wait();
        Interlocked.Exchange(ref _lentBehind, _written); // said before what sends is looked at: one of the two sees the other
        if (_isOver)
            GiveBack();
        return WaitAsync(pipe.FlushAsync(), back);
    }

    /// <summary>False when it is not worth it, or they are not all in arrays, which .NET sends several of at once.</summary>
    private bool TryLend(ReadOnlySpan<ReadOnlyMemory<byte>> pieces)
    {
        long length = 0;
        foreach (ReadOnlyMemory<byte> piece in pieces)
            length += piece.Length;
        if (length < Worth)
            return false;
        _lent.Clear();
        foreach (ReadOnlyMemory<byte> piece in pieces)
        {
            if (!MemoryMarshal.TryGetArray(piece, out ArraySegment<byte> array))
                return false;
            if (array.Count > 0)
                _lent.Add(array);
        }

        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<FlushResult> WaitAsync(ValueTask<FlushResult> flushing, ValueTask back)
    {
        FlushResult flushed = await flushing.ConfigureAwait(false);
        await back.ConfigureAwait(false); // whatever became of the connection: until then, what was lent is read
        return new FlushResult(flushed.IsCanceled, flushed.IsCompleted || _isOver);
    }

    /// <summary>What was lent is read no more, if anything was.</summary>
    private void GiveBack()
    {
        if (Interlocked.Exchange(ref _lentBehind, Nothing) == Nothing)
            return;
        _lent.Clear();
        _isBack.Set();
    }

    private ValueTask<SocketError> SendAsync(SocketOperation operation, Socket socket, ReadOnlySequence<byte> bytes, List<ArraySegment<byte>>? lent)
    {
        if (_mostAtOnce == int.MaxValue)
            return operation.SendAsync(socket, bytes, lent);
        long length = bytes.Length;
        foreach (ArraySegment<byte> one in lent ?? [])
            length += one.Count;
        return length <= _mostAtOnce ? operation.SendAsync(socket, bytes, lent) : SendSomeByOneAsync(operation, socket, bytes, lent);
    }

    private async ValueTask<SocketError> SendSomeByOneAsync(SocketOperation operation, Socket socket, ReadOnlySequence<byte> bytes, List<ArraySegment<byte>>? lent)
    {
        List<ArraySegment<byte>> some = _some ??= [];
        for (int piece = 0, at = 0; !bytes.IsEmpty || piece < lent?.Count;)
        {
            ReadOnlySequence<byte> first = bytes.Length > _mostAtOnce ? bytes.Slice(0, _mostAtOnce) : bytes;
            bytes = bytes.Slice(first.End);
            int room = _mostAtOnce - (int)first.Length;
            some.Clear();
            while (room > 0 && piece < lent?.Count)
            {
                ArraySegment<byte> next = lent[piece].Slice(at, Math.Min(lent[piece].Count - at, room));
                some.Add(next);
                (room, at) = (room - next.Count, at + next.Count);
                if (at == lent[piece].Count)
                    (piece, at) = (piece + 1, 0);
            }

            SocketError error = await operation.SendAsync(socket, first, some.Count > 0 ? some : null).ConfigureAwait(false);
            if (error != SocketError.Success)
                return error;
        }

        some.Clear();
        return SocketError.Success;
    }

    /// <summary>Sends what is written, until the writer or the client ends it. True: the writer did.</summary>
    public async Task<bool> SendAsync(Socket socket, PipeReader reader)
    {
        using var operation = new SocketOperation();
        long sent = 0;
        try
        {
            while (true)
            {
                ReadResult read = await reader.ReadAsync().ConfigureAwait(false);
                sent += read.Buffer.Length;
                bool lends = Volatile.Read(ref _lentBehind) == sent && !read.Buffer.IsEmpty;
                if (!read.Buffer.IsEmpty && await SendAsync(operation, socket, read.Buffer, lends ? _lent : null).ConfigureAwait(false) != SocketError.Success)
                    return false;
                reader.AdvanceTo(read.Buffer.End);
                if (lends)
                    GiveBack();
                if (read.IsCompleted)
                    return true;
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return false; // the client is gone, or the connection was cut
        }
        finally
        {
            _isOver = true;
            Interlocked.MemoryBarrier();
            GiveBack();
        }
    }
}
