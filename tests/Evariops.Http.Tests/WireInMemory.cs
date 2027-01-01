using System.Buffers;
using System.IO.Pipelines;

namespace Evariops.Http.Tests;

/// <summary>The bytes of a connection without a network: what the client sends and gets are two pipes in memory.</summary>
/// <param name="output">What the server writes to instead, for a test that has it fail there.</param>
/// <param name="segment">The bytes of each piece of their memory, or -1: as .NET has them.</param>
internal class WireInMemory(PipeWriter? output = null, int segment = -1) : IDuplexPipe
{
    // The server runs inside of what a test sends: when that returns, it has done all it could with it
    private static PipeOptions Inline(int segment) => new(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline, minimumSegmentSize: segment, useSynchronizationContext: false);

    private readonly Pipe _sent = new(Inline(segment)), _answered = new(Inline(segment));

    public PipeReader Input => _sent.Reader;

    public PipeWriter Output => output ?? _answered.Writer;

    public async Task SendAsync(byte[] bytes) => await _sent.Writer.WriteAsync(bytes);

    /// <summary>The same in one piece, however long that is.</summary>
    public async Task SendWholeAsync(byte[] bytes)
    {
        bytes.CopyTo(_sent.Writer.GetMemory(bytes.Length));
        _sent.Writer.Advance(bytes.Length);
        await _sent.Writer.FlushAsync();
    }

    /// <summary>What the host does with a connection that is cut, or over: both ways end, and what lay there is forgotten.</summary>
    public void Forget()
    {
        _sent.Writer.Complete();
        _sent.Reader.Complete();
        _answered.Reader.Complete();
        _answered.Writer.Complete();
    }

    private readonly CancellationTokenSource _left = new();

    /// <summary>Cancelled once the client has left, as a host tells it.</summary>
    protected CancellationToken Left => _left.Token;

    /// <summary>Nothing more is sent.</summary>
    public ValueTask LeaveAsync()
    {
        _left.Cancel();
        return _sent.Writer.CompleteAsync();
    }

    /// <summary>What the server has answered and flushed up to now, which is read no more.</summary>
    public byte[] TakeAnswer()
    {
        if (!_answered.Reader.TryRead(out ReadResult read))
            return [];
        byte[] answer = read.Buffer.ToArray();
        _answered.Reader.AdvanceTo(read.Buffer.End);
        return answer;
    }

    /// <summary>All that the server answered, once it is done.</summary>
    protected async Task<byte[]> TakeWholeAsync()
    {
        await _answered.Writer.CompleteAsync();
        ReadResult all = await _answered.Reader.ReadAtLeastAsync(int.MaxValue);
        return all.Buffer.ToArray();
    }
}
