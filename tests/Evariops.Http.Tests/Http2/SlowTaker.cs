using System.Buffers;
using System.IO.Pipelines;
using Evariops.Http.Buffers;

namespace Evariops.Http.Tests.Http2;

/// <summary>A transport whose client is slow: it reads what it is to send only once it is told to, as a kernel would.</summary>
internal sealed class SlowTaker : PipeWriter, ITakesPieces
{
    private readonly ArrayBufferWriter<byte> _taken = new();
    private TaskCompletionSource<FlushResult>? _over;

    public ReadOnlyMemory<byte>[] Held { get; private set; } = [];

    public bool IsHeld => _over is not null;

    public int Worth => 0;

    public int AtOnce => int.MaxValue;

    public ValueTask<FlushResult> SendAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces)
    {
        Assert.Null(_over);
        Held = pieces.ToArray();
        _over = new TaskCompletionSource<FlushResult>();
        return new ValueTask<FlushResult>(_over.Task);
    }

    public ValueTask<FlushResult> SendAsync(PooledBuffer bytes)
    {
        ReadOnlyMemory<byte> all = bytes.WrittenMemory;
        return SendAsync(new ReadOnlySpan<ReadOnlyMemory<byte>>(in all));
    }

    /// <summary>Reads what it has, and is done with it: the connection goes on in here.</summary>
    public void Take()
    {
        foreach (ReadOnlyMemory<byte> piece in Held)
            _taken.Write(piece.Span);
        (TaskCompletionSource<FlushResult>? over, _over, Held) = (_over, null, []);
        over?.SetResult(default);
    }

    /// <summary>The same until there is nothing more. Gives all that was taken since the last time.</summary>
    public byte[] TakeAll()
    {
        while (IsHeld)
            Take();
        return Taken();
    }

    /// <summary>What it took since the last time.</summary>
    public byte[] Taken()
    {
        byte[] all = _taken.WrittenSpan.ToArray();
        _taken.Clear();
        return all;
    }

    public override Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

    public override Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();

    public override void Advance(int bytes) => throw new NotSupportedException();

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override void CancelPendingFlush()
    {
    }

    public override void Complete(Exception? exception = null)
    {
    }
}
