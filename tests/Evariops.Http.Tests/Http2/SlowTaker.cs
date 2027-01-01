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

    /// <summary>The times that it has read what it was to send.</summary>
    public int Taken { get; private set; }

    public int Worth => 0;

    public bool ReadsLater => true;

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

    /// <summary>Reads what it has, and is done with it: the connection goes on in here. Gives that, and what was written before.</summary>
    public byte[] Take()
    {
        foreach (ReadOnlyMemory<byte> piece in Held)
            _taken.Write(piece.Span);
        byte[] all = _taken.WrittenSpan.ToArray();
        _taken.Clear();
        Taken += IsHeld ? 1 : 0;
        (TaskCompletionSource<FlushResult>? over, _over, Held) = (_over, null, []);
        over?.SetResult(default);
        return all;
    }

    /// <summary>The same until there is nothing more.</summary>
    public byte[] TakeAll()
    {
        var all = new List<byte>();
        do
            all.AddRange(Take());
        while (IsHeld);
        return [.. all];
    }

    // What is written before the pieces leaves with them, and by itself at once
    public override Memory<byte> GetMemory(int sizeHint = 0) => _taken.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => _taken.GetSpan(sizeHint);

    public override void Advance(int bytes)
    {
        Assert.Null(_over);
        _taken.Advance(bytes);
    }

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes => 0;

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => default;

    public override void CancelPendingFlush()
    {
    }

    public override void Complete(Exception? exception = null)
    {
    }
}
