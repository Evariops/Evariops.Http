using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;

namespace Evariops.Http.Tests.Http3;

/// <summary>A connection of HTTP/3 served by the engine over a QUIC that is made of pipes in memory, and the client at its other end.</summary>
internal sealed class QuicInMemory : IQuicConnection
{
    private sealed class Watch(QuicInMemory connection, CancellationToken stopping) : ConnectionWatch(stopping)
    {
        protected internal override void Abort(string reason) => connection.Close(-1);

        internal override bool IsHere => !connection.IsElsewhere;

        internal override async ValueTask ComeBackAsync()
        {
            await Task.Yield();
            connection.ComesBack++;
            connection.IsElsewhere = false;
        }
    }

    /// <summary>Whether what serves the connection goes on by another thread than the one that is to, and how many times it came back.</summary>
    public bool IsElsewhere { get; set; }

    public int ComesBack { get; private set; }

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);

    public Lane Lane { get; } = new();

    private readonly Channel<IQuicStream?> _begun = Channel.CreateUnbounded<IQuicStream?>();
    private readonly TaskCompletionSource<QuicInMemoryStream> _control = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<long> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<QuicInMemoryStream> _streams = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly Watch _watch;
    private long _requests, _others;

    private readonly Exception? _failsToTell;

    /// <param name="router">What it serves.</param>
    /// <param name="observer">Who is told of what becomes of it.</param>
    /// <param name="limits">What its client may ask.</param>
    /// <param name="failsToTell">What the server is thrown when it says how the connection goes, if it is to fail there.</param>
    public QuicInMemory(Router router, Observer? observer = null, HttpServerLimits? limits = null, Exception? failsToTell = null)
    {
        _failsToTell = failsToTell;
        _watch = new Watch(this, _stopping.Token) { Observer = observer ?? Observer.None, Limits = limits ?? HttpServerLimits.Default };
        Served = new Http3Connection(this, router, _watch).RunAsync();
    }

    public Task Served { get; }

    /// <summary>The error that the server closed the connection with.</summary>
    public Task<long> Closed => _closed.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    public bool IsClosed => _closed.Task.IsCompleted;

    /// <summary>What the server says of the connection.</summary>
    public Task<QuicInMemoryStream> Control => _control.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    public void Stop() => _stopping.Cancel();

    /// <summary>So many seconds pass.</summary>
    public void Wait(int seconds)
    {
        for (int i = 0; i < seconds; i++)
            _watch.Look();
    }

    // ---- The client --------------------------------------------------------------------------------------------

    /// <summary>A stream of the client. It takes <paramref name="window"/> bytes that it does not read, and no more.</summary>
    public QuicInMemoryStream Open(bool isRequest = true, int window = 1 << 20, Exception? failsToRead = null, Exception? failsToWrite = null, Exception? failsToEnd = null)
    {
        QuicInMemoryStream stream;
        lock (_streams)
        {
            stream = new QuicInMemoryStream(isRequest ? 4 * _requests++ : 4 * _others++ + 2, isRequest, window) { FailsToRead = failsToRead, FailsToWrite = failsToWrite, FailsToEnd = failsToEnd };
            _streams.Add(stream);
        }

        if (!_begun.Writer.TryWrite(stream))
            stream.IsTooLate(); // the server has closed the connection already, and never hears of it
        return stream;
    }

    /// <summary>A stream that says what it is, and goes on.</summary>
    public async Task<QuicInMemoryStream> OpenOtherAsync(params byte[] bytes)
    {
        QuicInMemoryStream stream = Open(isRequest: false);
        await stream.SendAsync(bytes);
        return stream;
    }

    /// <summary>A request that is whole.</summary>
    public async Task<QuicInMemoryStream> AskAsync(params byte[][] frames)
    {
        QuicInMemoryStream stream = Open();
        await stream.SendAsync([.. frames.SelectMany(static f => f)], ends: true);
        return stream;
    }

    /// <summary>The client ends the connection.</summary>
    public void Leave() => End(new IOException("The client left."));

    private void End(IOException reason)
    {
        _begun.Writer.TryComplete();
        lock (_streams)
            _streams.ForEach(s => s.Cut(reason));
    }

    // ---- What the engine sees ----------------------------------------------------------------------------------

    async ValueTask<IQuicStream?> IQuicConnection.AcceptAsync() => await _begun.Reader.WaitToReadAsync() && _begun.Reader.TryRead(out IQuicStream? stream) ? stream : null;

    ValueTask<IQuicStream> IQuicConnection.OpenAsync()
    {
        var control = new QuicInMemoryStream(3, isRequest: false, window: 1 << 20) { FailsToWrite = _failsToTell };
        _control.TrySetResult(control);
        return new(control);
    }

    public void Close(long error)
    {
        _closed.TrySetResult(error);
        End(new IOException("The server closed the connection."));
    }
}

/// <summary>A stream of both ends. What the client does is public, and what the server does is by the interface.</summary>
internal sealed class QuicInMemoryStream(long id, bool isRequest, int window) : IQuicStream
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);

    private readonly Pipe _sent = new(new PipeOptions(useSynchronizationContext: false));
    private readonly Pipe _answered = new(new PipeOptions(pauseWriterThreshold: window, resumeWriterThreshold: Math.Max(1, window / 2), useSynchronizationContext: false));
    private readonly TaskCompletionSource<long> _readRefused = new(TaskCreationOptions.RunContinuationsAsynchronously), _answerCut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _full = new(TaskCreationOptions.RunContinuationsAsynchronously), _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isEnded;
    private long _sentBytes, _takenBytes;
    private volatile bool _isAwaited; // by the server
    private int _writes; // of the server, that it has not gone on from

    public long Id => id;

    bool IQuicStream.IsBidirectional => isRequest;

    bool IQuicStream.IsEnded => _isEnded;

    /// <summary>What the server is thrown when it reads the stream, writes to it, or has done with it, if it is to fail there.</summary>
    public Exception? FailsToRead { get; init; }

    public Exception? FailsToWrite { get; init; }

    public Exception? FailsToEnd { get; init; }

    // ---- The client --------------------------------------------------------------------------------------------

    /// <summary>The error that the server refused the rest of the request with.</summary>
    public Task<long> ReadRefused => _readRefused.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    public bool IsReadRefused => _readRefused.Task.IsCompleted;

    /// <summary>The error that the server cut its response with.</summary>
    public Task<long> AnswerCut => _answerCut.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    public bool IsAnswerCut => _answerCut.Task.IsCompleted;

    /// <summary>The server waits for the client to take what it was sent: its time may go on.</summary>
    public Task Full => _full.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    /// <summary>The server has done with the stream.</summary>
    public Task Over => _over.Task.WaitAsync(s_patience, TestContext.Current.CancellationToken);

    public async Task SendAsync(byte[] bytes, bool ends = false)
    {
        if (IsReadRefused)
            return; // the server wants no more
        _sentBytes += bytes.Length;
        _sent.Writer.Write(bytes);
        if (ends)
            await _sent.Writer.CompleteAsync(); // which comes with the bytes
        else
            await _sent.Writer.FlushAsync();
    }

    /// <summary>Over once the server has read all that was sent, waits for more, and has seen what it wrote leave: its time may go on.</summary>
    public async Task TakenAsync()
    {
        for (int i = 0; i < 5000 && !IsTaken(); i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        Assert.True(IsTaken());

        bool IsTaken() => Volatile.Read(ref _takenBytes) == _sentBytes && _isAwaited && Volatile.Read(ref _writes) == 0; // the second is false when it takes any
    }

    /// <summary>What it was sending is given up.</summary>
    public void Reset()
    {
        _sent.Writer.Complete(new IOException("The client reset the stream."));
        _left.CancelAsync();
    }

    /// <summary>It reads no more.</summary>
    public void StopReading()
    {
        _answered.Reader.Complete();
        _left.CancelAsync();
    }

    private readonly CancellationTokenSource _left = new();

    CancellationToken IQuicStream.ClientLeft => _left.Token;

    /// <summary>All that the server sends, until it ends its side.</summary>
    public async Task<byte[]> ReadAllAsync()
    {
        var all = new List<byte>();
        while (await TakeAsync() is { Length: > 0 } piece)
            all.AddRange(piece);
        return [.. all];
    }

    /// <summary>What the server has sent since, once there is something; nothing, once it has ended its side.</summary>
    public async Task<byte[]> TakeAsync()
    {
        ReadResult read = await _answered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(s_patience, TestContext.Current.CancellationToken);
        byte[] bytes = read.Buffer.ToArray();
        _answered.Reader.AdvanceTo(read.Buffer.End);
        return bytes;
    }

    /// <summary>The frames of the whole response.</summary>
    public async Task<List<(long Type, byte[] Payload)>> AnswerAsync() => Http3Client.Read(await ReadAllAsync());

    // ---- The server --------------------------------------------------------------------------------------------

    private byte[] _given = [];
    private volatile bool _isLeft;

    /// <summary>It would be that of another request by then.</summary>
    private void IsStillHad()
    {
        if (_isLeft)
            throw new InvalidOperationException("The server has said that it knows nothing of the stream any more.");
    }

    /// <summary>Whether the server has done with it for good.</summary>
    public bool IsLeft => _isLeft;

    void IQuicStream.Leave()
    {
        IsStillHad();
        _isLeft = true;
    }

    async ValueTask<ReadOnlyMemory<byte>> IQuicStream.ReadAsync()
    {
        IsStillHad();
        _given.AsSpan().Fill(0xEE); // whoever read it before has no business there any more
        if (FailsToRead is not null)
            throw FailsToRead;
        if (_readRefused.Task.IsCompleted)
            throw new IOException("The server does not read any more.");
        ValueTask<ReadResult> reading = _sent.Reader.ReadAsync();
        _isAwaited = !reading.IsCompleted;
        ReadResult read = await reading;
        _isAwaited = false;
        if (read.IsCanceled)
            throw new IOException("The server does not read any more.");
        _given = read.Buffer.ToArray();
        _isEnded = read.IsCompleted;
        Volatile.Write(ref _takenBytes, _takenBytes + _given.Length);
        _sent.Reader.AdvanceTo(read.Buffer.End);
        return _given;
    }

    ValueTask IQuicStream.WriteAsync(in QuicPiece piece)
    {
        IsStillHad();
        Interlocked.Increment(ref _writes);
        return new(new Writing(this, piece), 0);
    }

    /// <summary>
    /// What the server writes. That begins once the server waits for it, and the server goes on inside of what ends it: a test knows when it has, and does not have a minute pass between the end and that.
    /// </summary>
    private sealed class Writing(QuicInMemoryStream stream, QuicPiece piece) : IValueTaskSource
    {
        private Exception? _error;

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => ValueTaskSourceStatus.Pending;

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => _ = WriteAsync(continuation, state);

        void IValueTaskSource.GetResult(short token)
        {
            if (_error is not null)
                ExceptionDispatchInfo.Throw(_error);
        }

        private async Task WriteAsync(Action<object?> goesOn, object? state)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // the server is still on its way out of its call
            try
            {
                await stream.WriteAsync(piece.Bytes, piece.IsLast).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _error = e;
            }

            if (piece.Array is not null)
                Arrays.Shared.Return(piece.Array); // the stream's to give back, once

            goesOn(state);
            Interlocked.Decrement(ref stream._writes);
        }
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> bytes, bool isLast)
    {
        if (_answerCut.Task.IsCompleted)
            throw new IOException("The server does not write any more.");
        if (FailsToWrite is not null)
            throw FailsToWrite;
        FlushResult flushed;
        try
        {
            ValueTask<FlushResult> flushing = _answered.Writer.WriteAsync(bytes);
            if (!flushing.IsCompleted)
                _full.TrySetResult();
            flushed = await flushing.ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (_answerCut.Task.IsCompleted)
        {
            throw new IOException("The server does not write any more."); // it was cut since: QUIC says it so, and a pipe does not
        }

        if (flushed.IsCompleted || flushed.IsCanceled)
            throw new IOException("The client does not read any more.");
        if (isLast)
            await _answered.Writer.CompleteAsync();
    }

    void IQuicStream.AbortRead(long error)
    {
        IsStillHad();
        if (!_readRefused.TrySetResult(error))
            return;
        _sent.Reader.CancelPendingRead();
        _sent.Writer.CancelPendingFlush(); // the client goes on, and sends no more
    }

    void IQuicStream.AbortWrite(long error)
    {
        IsStillHad();
        _left.CancelAsync();
        if (_answerCut.TrySetResult(error))
            Cut(_answered, new IOException($"The server cut its response: {error:x}."));
    }

    ValueTask IAsyncDisposable.DisposeAsync()
    {
        _over.TrySetResult();
        return FailsToEnd is null ? default : ValueTask.FromException(FailsToEnd);
    }

    /// <summary>It was opened once the connection was over: the server never has it.</summary>
    public void IsTooLate()
    {
        Cut(new IOException("The connection is closed."));
        _over.TrySetResult();
    }

    /// <summary>The connection is over, and the stream with it.</summary>
    public void Cut(IOException reason)
    {
        _left.CancelAsync();
        _readRefused.TrySetResult(-1);
        _answerCut.TrySetResult(-1);
        _sent.Reader.CancelPendingRead();
        _sent.Writer.CancelPendingFlush();
        Cut(_answered, reason);
    }

    private static void Cut(Pipe pipe, IOException reason)
    {
        pipe.Writer.CancelPendingFlush();
        pipe.Writer.Complete(reason);
    }
}

/// <summary>The bytes of a client of HTTP/3, as few as a test needs.</summary>
internal static class Http3Client
{
    public const long Data = 0, Headers = 1, CancelPush = 3, Settings = 4, PushPromise = 5, GoAway = 7, MaxPushId = 0xD;

    public static byte[] Number(long value)
    {
        var bytes = new byte[8];
        return bytes[..Varint.Write(bytes, value)];
    }

    public static byte[] Frame(long type, params byte[] payload) => [.. Number(type), .. Number(payload.Length), .. payload];

    /// <summary>A field that names nothing of a table.</summary>
    public static byte[] Literal(string name, string value) => [.. Length(0x20, 7, name.Length), .. Encoding.Latin1.GetBytes(name), .. Length(0, 0x7F, value.Length), .. Encoding.Latin1.GetBytes(value)];

    private static byte[] Length(int first, int mask, int value)
    {
        if (value < mask)
            return [(byte)(first | value)];
        var bytes = new List<byte> { (byte)(first | mask) };
        for (value -= mask; value >= 0x80; value >>= 7)
            bytes.Add((byte)(value | 0x80));
        bytes.Add((byte)value);
        return [.. bytes];
    }

    public static byte[] Block(params byte[][] fields) => Frame(Headers, [0, 0, .. fields.SelectMany(static f => f)]);

    public static byte[][] Request(string method = "GET", string path = "/") =>
        [Literal(":method", method), Literal(":scheme", "https"), Literal(":authority", "a"), Literal(":path", path)];

    public static byte[] Get(string path = "/") => Block(Request("GET", path));

    /// <summary>The frames that there are. While more comes, the last may be cut anywhere: it is left out then.</summary>
    public static List<(long Type, byte[] Payload)> Read(byte[] bytes, bool isAll = true)
    {
        var frames = new List<(long, byte[])>();
        for (int at = 0; at < bytes.Length;)
        {
            if (!isAll && !(Varint.TryRead(bytes.AsSpan(at), out _, out int one) && Varint.TryRead(bytes.AsSpan(at + one), out long told, out int other) && at + one + other + told <= bytes.Length))
                break;
            Assert.True(Varint.TryRead(bytes.AsSpan(at), out long type, out int first) && Varint.TryRead(bytes.AsSpan(at + first), out _, out _));
            Varint.TryRead(bytes.AsSpan(at + first), out long length, out int second);
            at += first + second;
            frames.Add((type, bytes[at..(at + (int)length)]));
            at += (int)length;
        }

        return frames;
    }

    /// <summary>The status that a block of headers begins with, as this server writes it.</summary>
    public static int StatusOf(byte[] block) => block[2] switch
    {
        0xFF => block[3] switch { 0 => 100, 1 => 204, 2 => 206, 3 => 302, 4 => 400, 5 => 403, 6 => 421, 7 => 425, 8 => 500, _ => -1 },
        >= 0xC0 => (block[2] & 0x3F) switch { 25 => 200, 26 => 304, 27 => 404, 28 => 503, _ => -1 },
        _ => int.Parse(Encoding.ASCII.GetString(block, 5, 3)),
    };

    /// <summary>The body of a response, of all its frames.</summary>
    public static byte[] BodyOf(IEnumerable<(long Type, byte[] Payload)> frames) => [.. frames.Where(static f => f.Type == Data).SelectMany(static f => f.Payload)];
}

/// <summary>For a test that reads and writes a stream itself.</summary>
internal static class QuicPieces
{
    private static readonly ConditionalWeakTable<IQuicStream, StrongBox<ReadOnlyMemory<byte>>> s_rests = [];

    /// <summary>As many bytes as there is room for, or 0: the client has ended its side. The rest of a piece is for the next time: the client may send as many more once all of it was read, and something else is.</summary>
    public static async ValueTask<int> ReadAsync(this IQuicStream stream, Memory<byte> into)
    {
        StrongBox<ReadOnlyMemory<byte>> rest = s_rests.GetOrCreateValue(stream);
        if (rest.Value.IsEmpty)
            rest.Value = await stream.ReadAsync();
        int count = Math.Min(into.Length, rest.Value.Length);
        rest.Value[..count].CopyTo(into);
        rest.Value = rest.Value[count..];
        return count;
    }

    /// <summary>The bytes are copied, as those of a response are that waits for its client.</summary>
    public static ValueTask WriteAsync(this IQuicStream stream, ReadOnlyMemory<byte> bytes, bool isLast)
    {
        if (bytes.IsEmpty)
            return stream.WriteAsync(new QuicPiece(default, IsLast: isLast));
        byte[] array = Arrays.Shared.Rent(bytes.Length);
        bytes.CopyTo(array);
        return stream.WriteAsync(new QuicPiece(array.AsMemory(0, bytes.Length), array, isLast));
    }
}
