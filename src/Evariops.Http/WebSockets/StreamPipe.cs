using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.WebSockets;

/// <summary>A stream of HTTP/2 or HTTP/3 as two pipes, for a protocol that runs inside of it: the body of its request, and that of its response.</summary>
internal sealed class StreamPipe : PipeReader
{
    private readonly StreamExchange _stream;
    private readonly PooledBuffer _held = new(); // read from the stream, and not used yet
    private ReadOnlySequence<byte> _given;
    private bool _isHeld;                        // what was given is that, rather than what the stream lent
    private int _examined;                       // of what is held: the reader wants more than that
    private bool _isEnded;
    private readonly int _number; // of the request that it is of: once that is over, the stream may be that of another

    public StreamPipe(StreamExchange stream)
    {
        _stream = stream;
        _number = stream.Number;
        Output = new Writer(stream);
    }

    public PipeWriter Output { get; }

    public void Release()
    {
        _held.Release();
        ((Writer)Output).Release();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        bool isCancelled = false;
        _isEnded |= _number != _stream.Number;
        if (_held.Length <= _examined && !_isEnded)
        {
            ReadOnlyMemory<byte> piece = await _stream.ReadAsync().ConfigureAwait(false);
            isCancelled = piece.IsEmpty && _stream.IsToldToStop;
            _isEnded = piece.IsEmpty && !isCancelled;
            if (_held.Length == 0 && !piece.IsEmpty)
            {
                _isHeld = false;
                _given = new ReadOnlySequence<byte>(piece);
                return new ReadResult(_given, isCanceled: false, isCompleted: false);
            }

            _held.Write(piece.Span);
        }

        _isHeld = true;
        _given = new ReadOnlySequence<byte>(_held.WrittenMemory);
        return new ReadResult(_given, isCancelled, _isEnded);
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        int used = (int)_given.Slice(_given.Start, consumed).Length, seen = (int)_given.Slice(_given.Start, examined).Length;
        if (_isHeld)
            _held.Consume(used);
        else
            _held.Write(_given.Slice(consumed)); // the stream lends it until the next read alone
        _given = default;
        _isHeld = true;
        _examined = seen - used;
    }

    public override bool TryRead(out ReadResult result)
    {
        result = default;
        return false; // what comes is asked for
    }

    public override void CancelPendingRead()
    {
        if (_number == _stream.Number)
            _stream.TellStop();
    }

    public override void Complete(Exception? exception = null)
    {
    }

    private sealed class Writer(StreamExchange stream) : PipeWriter
    {
        private readonly PooledBuffer _text = new();
        private readonly int _number = stream.Number;

        public void Release() => _text.Release();

        public override Memory<byte> GetMemory(int sizeHint = 0) => _text.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => _text.GetSpan(sizeHint);

        public override void Advance(int bytes) => _text.Advance(bytes);

        /// <summary>The stream copies what it is given before it gives back the hand.</summary>
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            ValueTask writing;
            if (_number != stream.Number)
            {
                _text.Release();
                return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true)); // it is over, as when its client has left: what is written is of no other request
            }

            try
            {
                writing = stream.WriteAsync(new BodyPiece(_text.Take(out byte[] array), array));
                if (writing.IsCompletedSuccessfully)
                    writing = stream.FlushAsync();
            }
            catch (IOException)
            {
                _text.Release();
                return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true)); // the client gave the stream up
            }

            _text.Release();
            return writing.IsCompletedSuccessfully ? default : FlushSlowly(writing);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<FlushResult> FlushSlowly(ValueTask writing)
        {
            try
            {
                await writing.ConfigureAwait(false);
                return default;
            }
            catch (IOException)
            {
                return new FlushResult(isCanceled: false, isCompleted: true);
            }
        }

        public override void CancelPendingFlush()
        {
        }

        public override void Complete(Exception? exception = null)
        {
        }
    }
}
