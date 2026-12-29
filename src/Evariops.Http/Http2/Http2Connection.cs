using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http2;

/// <summary>
/// A connection of HTTP/2 (RFC 9113). The frames that came together are read in one turn; a handler that does not wait runs in it, and its
/// response leaves with the others of that turn. One that waits goes on wherever it is resumed: whoever writes to the connection holds it first.
/// </summary>
internal sealed class Http2Connection
{
    private const int Data = 0, Headers = 1, Priority = 2, RstStream = 3, Settings = 4, PushPromise = 5, Ping = 6, GoAwayFrame = 7, WindowUpdate = 8, Continuation = 9;
    private const byte EndStream = 1, Ack = 1, EndHeaders = 4, Padded = 8, HasPriority = 0x20;

    private const int FrameHeader = 9, MostFrame = 16384;
    private const int MostStreams = 256;
    private const int StreamWindow = 768 * 1024, ConnectionWindow = 1024 * 1024;
    private const int MostBlock = 64 * 1024;            // of the headers of a request, in all its frames
    private const int MostUnsent = 256 * 1024;          // of a client that does not read: nothing more is taken from it
    private const int PerTurn = 64 * 1024;              // of the bodies that wait, between two flushes
    private const int MostHeld = 1024 * 1024;           // of responses that the client does not take: its next requests wait until it does
    private const int MostNoise = 10_000, NoiseOfReset = 10; // what a client makes this work for without asking for anything...
    private const int NoiseForgotten = 100;                  // ... each second of it
    private const long MostWindow = int.MaxValue;
    private const int MostSpare = 32;

    private static ReadOnlySpan<byte> Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private readonly Router _router;
    private readonly ConnectionWatch _watch;
    private readonly Dictionary<int, Http2Stream> _streams = [];
    private readonly Queue<Http2Stream> _sending = new(); // those that have something to send, and room for it
    private readonly Queue<Http2Stream> _parked = new();  // requests whose client is to take some of its responses first
    private long _held;                                   // of these responses, in memory of the connection
    private readonly HpackDecoder _decoder = new();
    private readonly HpackEncoder _encoder = new();
    private readonly PooledBuffer _out = new();
    private readonly Stack<Http2Stream> _spare = new();

    private readonly Lock _hold = new();
    private int _holder; // the thread that holds the connection

    private bool _hasPreface, _hasSettings, _isOver, _isClosed, _isFlushing, _isStopping;
    private TaskCompletionSource? _room;

    private long _sendWindow = 65535;
    private int _clientWindow = 65535, _clientFrame = MostFrame;
    private long _receiveWindow = ConnectionWindow;
    private int _credit, _noise;
    private int _last;      // the highest stream the client began...
    private int _firstUsed; // ... and from where on it left none out
    private int _lastServed; // the highest when the server stopped: those after it are refused

    // The headers that are not whole yet
    private PooledBuffer? _block;
    private int _blockStream;
    private bool _blockEndsStream;

    public Http2Connection(PipeReader input, PipeWriter output, Router router, ConnectionWatch watch)
    {
        _input = input;
        _output = output;
        _router = router;
        _watch = watch;
        watch.WaitsFor = WaitsFor;
    }

    private long _moved, _movedThen; // bytes of bodies, sent and received
    private int _turns, _turnsThen;  // of frames read

    /// <summary>
    /// Once a second. The next request, when none runs and no frame came either. Or its client, when a request waits for its body, or a response for the
    /// client's window, and nothing comes.
    /// </summary>
    private ConnectionWatch.For WaitsFor()
    {
        if (_noise > 0)
        {
            bool takenForThat = Enter();
            _noise = Math.Max(0, _noise - NoiseForgotten);
            Exit(takenForThat);
        }

        if (_streams.Count == 0) // read without the connection: one that begins now is seen the next time
        {
            bool came = _turns != _turnsThen;
            _turnsThen = _turns;
            return came ? ConnectionWatch.For.Nothing : ConnectionWatch.For.Request;
        }

        bool taken = Enter();
        try
        {
            EndThoseThatLinger();
            if (_isStopping)
                TellStreamsToStop(); // some may have become WebSockets since
            bool hasMoved = _moved != _movedThen;
            _movedThen = _moved;
            if (hasMoved)
                return ConnectionWatch.For.Nothing;
            foreach (Http2Stream stream in _streams.Values)
            {
                if (stream.WaitsForClient)
                    return ConnectionWatch.For.Room;
            }

            return ConnectionWatch.For.Nothing;
        }
        finally
        {
            Exit(taken);
        }
    }

    private const int MostLinger = 5; // seconds

    /// <summary>Their responses have left, all of them, and their clients do not end their side: no more is wanted (RFC 9113, 8.1).</summary>
    private void EndThoseThatLinger()
    {
        List<Http2Stream>? late = null;
        foreach (Http2Stream stream in _streams.Values)
        {
            if (stream.IsServed && stream.IsSent && ++stream.Lingered > MostLinger)
                (late ??= []).Add(stream);
        }

        foreach (Http2Stream stream in late ?? [])
        {
            Reset(stream, Http2Error.None);
            Over(stream);
        }
    }

    // ---- Who holds the connection ---------------------------------------------------------------------------

    /// <summary>Takes the connection, unless this thread has it already: false then.</summary>
    public bool Enter()
    {
        int here = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _holder) == here)
            return false;
        _hold.Enter();
        _holder = here;
        return true;
    }

    /// <summary>Gives it back, once what was written has left.</summary>
    public void Exit(bool taken)
    {
        if (!taken)
            return;
        Send();
        _holder = 0;
        _hold.Exit();
    }

    // ---- Reading --------------------------------------------------------------------------------------------

    public async Task RunAsync()
    {
        try
        {
            Begin();
            while (true)
            {
                ValueTask<ReadResult> reading = _input.ReadAsync();
                if (!reading.IsCompleted)
                    _watch.Waits(!_hasSettings ? ConnectionWatch.For.Head : ConnectionWatch.For.Nothing); // then see WaitsFor
                ReadResult read = await reading.ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;
                Task? room = Turn(ref buffer, read.IsCanceled);
                _input.AdvanceTo(buffer.Start, buffer.End);
                if (room is not null)
                {
                    _watch.Waits(ConnectionWatch.For.Room);
                    await room.ConfigureAwait(false);
                    _watch.Waits(ConnectionWatch.For.Nothing);
                }

                if (_isOver || read.IsCompleted)
                    return;
            }
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
        }
        finally
        {
            _watch.Waits(ConnectionWatch.For.Nothing);
            End();
        }
    }

    private void Begin()
    {
        bool taken = Enter();
        Span<byte> settings = stackalloc byte[24];
        WriteSetting(settings, 3, MostStreams);
        WriteSetting(settings[6..], 4, StreamWindow);
        WriteSetting(settings[12..], 6, Head.MostBytes);
        WriteSetting(settings[18..], 8, 1); // WebSockets are served too (RFC 8441)
        WriteFrame(Settings, 0, 0, settings);
        WriteNumber(WindowUpdate, 0, ConnectionWindow - 65535);
        Exit(taken);
    }

    private static void WriteSetting(Span<byte> span, ushort id, uint value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(span, id);
        BinaryPrimitives.WriteUInt32BigEndian(span[2..], value);
    }

    /// <summary>The connection is over: so is whatever still waits for it.</summary>
    private void End()
    {
        bool taken = Enter();
        _isOver = _isClosed = true;
        foreach (Http2Stream stream in _streams.Values.ToArray())
        {
            _streams.Remove(stream.Id);
            Drop(stream);
        }

        while (_parked.TryDequeue(out Http2Stream? stream))
            Recycle(stream);
        _block?.Release();
        _out.Release();
        _holder = 0;
        if (taken)
            _hold.Exit();
    }

    /// <summary>Reads the frames that came. What it gives, if anything, is over once the client has read enough of what it was sent.</summary>
    private Task? Turn(ref ReadOnlySequence<byte> buffer, bool stops)
    {
        bool taken = Enter();
        _turns++;
        try
        {
            if (stops)
                Stop();
            if (_hasPreface || TakePreface(ref buffer))
                TakeFrames(ref buffer);
        }
        catch (Http2Exception e)
        {
            Fail(e.Error);
        }
        catch (HeaderBlockException)
        {
            Fail(Http2Error.Compression);
        }
        finally
        {
            Exit(taken);
        }

        if (!_isFlushing || (_out.Length <= MostUnsent && !_isOver))
            return null;
        taken = Enter();
        Task? room = _isFlushing ? (_room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;
        Exit(taken);
        return room;
    }

    /// <summary>The server stops, or nothing was asked for long: the client begins no more requests here, those that run are answered.</summary>
    private void Stop()
    {
        if (!_isStopping)
            _lastServed = _last;
        _isStopping = true;
        WriteGoAway(Http2Error.None);
        TellStreamsToStop();
        _isOver = _streams.Count == 0;
    }

    private void TellStreamsToStop()
    {
        foreach (Http2Stream stream in _streams.Values.ToArray()) // some may be over before the next is told
            stream.TellStop();
    }

    private void Fail(Http2Error error)
    {
        WriteGoAway(error);
        _watch.ClientStillSends = true;
        _isOver = true;
    }

    private void WriteGoAway(Http2Error error)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(payload, _isStopping ? _lastServed : _last); // once told, it does not grow
        BinaryPrimitives.WriteUInt32BigEndian(payload[4..], (uint)error);
        WriteFrame(GoAwayFrame, 0, 0, payload);
    }

    private bool TakePreface(ref ReadOnlySequence<byte> buffer)
    {
        Span<byte> start = stackalloc byte[Preface.Length];
        int length = (int)Math.Min(buffer.Length, start.Length);
        buffer.Slice(0, length).CopyTo(start);
        if (!start[..length].SequenceEqual(Preface[..length]))
            throw new Http2Exception(Http2Error.Protocol, "This is not HTTP/2.");
        if (length < Preface.Length)
            return false;
        buffer = buffer.Slice(length);
        return _hasPreface = true;
    }

    private void TakeFrames(ref ReadOnlySequence<byte> buffer)
    {
        ReadOnlySpan<byte> span = buffer.FirstSpan;
        int at = 0;
        while (!_isOver)
        {
            ReadOnlySpan<byte> rest = span[at..];
            if (rest.Length >= FrameHeader)
            {
                int length = LengthOf(rest);
                if (rest.Length >= FrameHeader + length)
                {
                    Take(rest[3], rest[4], BinaryPrimitives.ReadInt32BigEndian(rest[5..]) & int.MaxValue, rest.Slice(FrameHeader, length));
                    at += FrameHeader + length;
                    continue;
                }
            }

            if (buffer.IsSingleSegment)
                break;
            buffer = buffer.Slice(at);
            at = 0;
            if (!TakeCut(ref buffer))
                return;
            span = buffer.FirstSpan;
        }

        buffer = buffer.Slice(at);
    }

    /// <summary>A frame that does not lie in one piece.</summary>
    private bool TakeCut(ref ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length < FrameHeader)
            return false;
        Span<byte> header = stackalloc byte[FrameHeader];
        buffer.Slice(0, FrameHeader).CopyTo(header);
        int length = LengthOf(header);
        if (buffer.Length < FrameHeader + length)
            return false;
        byte[] payload = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            buffer.Slice(FrameHeader, length).CopyTo(payload);
            Take(header[3], header[4], BinaryPrimitives.ReadInt32BigEndian(header[5..]) & int.MaxValue, payload.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }

        buffer = buffer.Slice(FrameHeader + length);
        return true;
    }

    private static int LengthOf(ReadOnlySpan<byte> header)
    {
        int length = (header[0] << 16) | (header[1] << 8) | header[2];
        return length <= MostFrame ? length : throw new Http2Exception(Http2Error.FrameSize, "A frame is too large.");
    }

    private void Take(byte type, byte flags, int id, ReadOnlySpan<byte> payload)
    {
        if (!_hasSettings && type != Settings)
            throw new Http2Exception(Http2Error.Protocol, "The settings come first.");
        if (_blockStream != 0 && (type != Continuation || id != _blockStream))
            throw new Http2Exception(Http2Error.Protocol, "The headers of a request are cut.");
        switch (type)
        {
            case Headers:
                TakeHeaders(flags, id, payload);
                break;
            case Data:
                TakeData(flags, id, payload);
                break;
            case WindowUpdate:
                TakeWindowUpdate(id, payload);
                break;
            case Settings:
                TakeSettings(flags, id, payload);
                break;
            case Continuation:
                TakeContinuation(flags, id, payload);
                break;
            case RstStream:
                Check(payload.Length == 4, Http2Error.FrameSize);
                Check(id != 0 && id <= _last, Http2Error.Protocol);
                Noise(NoiseOfReset);
                if (_streams.Remove(id, out Http2Stream? reset))
                    Drop(reset);
                break;
            case Ping:
                Check(payload.Length == 8, Http2Error.FrameSize);
                Check(id == 0, Http2Error.Protocol);
                Noise(1);
                if ((flags & Ack) == 0)
                    WriteFrame(Ping, Ack, 0, payload);
                break;
            case Priority:
                Check(id != 0, Http2Error.Protocol);
                Noise(1);
                if (payload.Length != 5)
                    ResetAny(id, Http2Error.FrameSize);
                else if ((BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue) == id)
                    ResetAny(id, Http2Error.Protocol);
                break;
            case GoAwayFrame:
                Check(id == 0, Http2Error.Protocol);
                Check(payload.Length >= 8, Http2Error.FrameSize);
                break; // what runs is answered; the client ends the connection
            case PushPromise:
                throw new Http2Exception(Http2Error.Protocol, "A client does not push.");
            default:
                Noise(1); // one that is not known is ignored
                break;
        }
    }

    private static void Check(bool isRight, Http2Error error)
    {
        if (!isRight)
            throw new Http2Exception(error, "A frame is not valid.");
    }

    private void Noise(int level)
    {
        if ((_noise += level) > MostNoise)
            throw new Http2Exception(Http2Error.EnhanceYourCalm, "The client asks for nothing.");
    }

    // ---- Requests -------------------------------------------------------------------------------------------

    private void TakeHeaders(byte flags, int id, ReadOnlySpan<byte> payload)
    {
        Check((id & 1) != 0, Http2Error.Protocol);
        payload = WithoutPadding(flags, payload);
        bool dependsOnItself = false;
        if ((flags & HasPriority) != 0)
        {
            Check(payload.Length >= 5, Http2Error.FrameSize);
            dependsOnItself = (BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue) == id;
            payload = payload[5..];
        }

        if (id > _last)
        {
            if (id != _last + 2 || _firstUsed == 0)
                _firstUsed = id;
            _last = id;
        }
        else if (!_streams.TryGetValue(id, out Http2Stream? known) || known.RemoteEnded)
        {
            Check(false, id >= _firstUsed ? Http2Error.StreamClosed : Http2Error.Protocol);
        }

        Check(!dependsOnItself, Http2Error.Protocol);
        bool ends = (flags & EndStream) != 0;
        if ((flags & EndHeaders) != 0)
        {
            TakeBlock(id, ends, payload);
            return;
        }

        _blockStream = id;
        _blockEndsStream = ends;
        (_block ??= new PooledBuffer()).Write(payload);
    }

    private static ReadOnlySpan<byte> WithoutPadding(byte flags, ReadOnlySpan<byte> payload)
    {
        if ((flags & Padded) == 0)
            return payload;
        Check(payload.Length >= 1, Http2Error.FrameSize);
        int padding = payload[0];
        Check(padding < payload.Length, Http2Error.Protocol);
        return payload[1..^padding];
    }

    private void TakeContinuation(byte flags, int id, ReadOnlySpan<byte> payload)
    {
        Check(_blockStream != 0 && id != 0, Http2Error.Protocol);
        if (payload.IsEmpty)
            Noise(NoiseOfReset);
        _block!.Write(payload);
        if (_block.Length > MostBlock)
            throw new Http2Exception(Http2Error.EnhanceYourCalm, "The headers are too large.");
        if ((flags & EndHeaders) == 0)
            return;
        _blockStream = 0;
        TakeBlock(id, _blockEndsStream, _block.Written);
        _block.Release();
    }

    private void TakeBlock(int id, bool ends, ReadOnlySpan<byte> block)
    {
        if (_streams.TryGetValue(id, out Http2Stream? open))
        {
            open.ExpectTrailers();
            _decoder.Decode(block, open);
            if (!ends || open.TooLarge || !open.IsValid() || !open.Receive(default, isLast: true))
                ResetAny(id, Http2Error.Protocol);
            else
                SeeWhetherDone(id);
            return;
        }

        Http2Stream stream = _spare.TryPop(out Http2Stream? spare) ? spare : new Http2Stream(this);
        stream.Begin(id, _clientWindow, StreamWindow, ends);
        _decoder.Decode(block, stream);
        if (_noise > 0)
            _noise--;
        if (!stream.IsValid())
            Refuse(stream, Http2Error.Protocol);
        else if (_streams.Count >= MostStreams || _isStopping)
            Refuse(stream, Http2Error.RefusedStream);
        else if (_held > MostHeld || _parked.Count > 0)
            Park(stream);
        else
            Serve(stream);
    }

    /// <summary>
    /// A response is written whole, whether its client takes it or not: one that asked for the largest again and again, and took none, had the server
    /// hold 256 of them for each of its connections. Its body may come meanwhile, within its window.
    /// </summary>
    private void Park(Http2Stream stream)
    {
        stream.IsKept = true;
        _streams.Add(stream.Id, stream);
        _parked.Enqueue(stream);
    }

    /// <summary>The client took enough: its requests that wait are served, for as long as it holds.</summary>
    private void ServeParked()
    {
        while (_held <= MostHeld && !_isOver && _parked.TryDequeue(out Http2Stream? stream))
        {
            if (stream.IsAborted)
                Recycle(stream); // given up meanwhile
            else
                Serve(stream);
        }
    }

    /// <summary>For a stream: so many more bytes of its response wait in memory of the connection, or so many fewer.</summary>
    public void Holds(long bytes) => _held += bytes;

    private void Refuse(Http2Stream stream, Http2Error error)
    {
        WriteNumber(RstStream, stream.Id, (int)error);
        Recycle(stream);
        Noise(NoiseOfReset);
    }

    private void Serve(Http2Stream stream)
    {
        ValueTask served = default;
        Exception? error = null;
        try
        {
            if (stream.TooLarge)
                stream.Respond(431);
            else if (stream.IsTargetTooLong)
                stream.Respond(414);
            else
                served = _router.Serve(stream);
        }
        catch (Exception e)
        {
            error = e;
        }

        if (served.IsCompletedSuccessfully && Complete(stream, error))
        {
            if (_out.Length >= PerTurn)
                Flush();
            return;
        }

        if (!stream.IsKept)
        {
            stream.IsKept = true;
            _streams.Add(stream.Id, stream);
        }

        if (!served.IsCompletedSuccessfully)
            _ = Follow(served, stream);
    }

    /// <summary>A handler that waits, until it is done.</summary>
    private async Task Follow(ValueTask served, Http2Stream stream)
    {
        Exception? error = null;
        try
        {
            await served.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e;
        }

        bool taken = Enter();
        Complete(stream, error);
        Exit(taken);
    }

    /// <summary>The handler is done. True when the stream is over too: nothing of its response waits.</summary>
    private bool Complete(Http2Stream stream, Exception? error)
    {
        stream.IsServed = true;
        stream.End(error);
        if (!IsDone(stream))
            return false;
        Over(stream);
        return true;
    }

    /// <summary>Whether both sides are done with the stream. The client may still be sending a body that nobody read: it is let end.</summary>
    private static bool IsDone(Http2Stream stream) => stream.IsServed && (stream.IsAborted || (stream.IsSent && stream.RemoteEnded));

    private void Over(Http2Stream stream)
    {
        if (stream.IsKept)
            _streams.Remove(stream.Id);
        Recycle(stream);
    }

    private void Recycle(Http2Stream stream)
    {
        Credit(stream.Uncredited);
        stream.Release();
        if (!stream.IsQueued && _spare.Count < MostSpare)
            _spare.Push(stream);
    }

    /// <summary>A stream that ends before its response. Whoever serves it learns it, and may be done before this returns.</summary>
    private void Drop(Http2Stream stream)
    {
        stream.IsKept = false;
        bool isServed = stream.IsServed;
        stream.Abort();
        if (isServed)
            Recycle(stream);
    }

    private void ResetAny(int id, Http2Error error)
    {
        WriteNumber(RstStream, id, (int)error);
        if (_streams.Remove(id, out Http2Stream? stream))
            Drop(stream);
        Noise(NoiseOfReset);
    }

    /// <summary>For the end of its handler: a response that is not whole.</summary>
    public void Reset(Http2Stream stream, Http2Error error)
    {
        WriteNumber(RstStream, stream.Id, (int)error);
        stream.Abort();
    }

    // ---- Bodies ---------------------------------------------------------------------------------------------

    private void TakeData(byte flags, int id, ReadOnlySpan<byte> payload)
    {
        Check(id != 0, Http2Error.Protocol);
        int length = payload.Length;
        if ((_receiveWindow -= length) < 0)
            throw new Http2Exception(Http2Error.FlowControl, "The client sends more than it may.");
        payload = WithoutPadding(flags, payload);
        bool isLast = (flags & EndStream) != 0;
        if (payload.IsEmpty && !isLast)
            Noise(1);
        if (!_streams.TryGetValue(id, out Http2Stream? stream) || stream.RemoteEnded)
        {
            Check(id <= _last, Http2Error.Protocol);
            Credit(length);
            ResetAny(id, Http2Error.StreamClosed);
            return;
        }

        if ((stream.ReceiveWindow -= length) < 0)
        {
            Credit(length);
            ResetAny(id, Http2Error.FlowControl);
            return;
        }

        _moved += payload.Length;
        stream.Uncredited += payload.Length;
        if (payload.Length < length)
            Read(stream, length - payload.Length, isPadding: true);
        if (!stream.Receive(payload, isLast))
            ResetAny(id, Http2Error.Protocol);
        else
            SeeWhetherDone(id);
    }

    /// <summary>After more of its body came, which whoever serves it may have ended with.</summary>
    private void SeeWhetherDone(int id)
    {
        if (!_streams.TryGetValue(id, out Http2Stream? stream) || !stream.IsServed || !stream.IsSent)
            return;
        if (stream.RemoteEnded)
        {
            Over(stream);
        }
        else if (stream.IsBodyLarge)
        {
            WriteNumber(RstStream, id, (int)Http2Error.None); // the rest of it is not wanted
            stream.Abort();
            Over(stream);
        }
    }

    /// <summary>Bytes of a body were read: the client may send as many more.</summary>
    public void Read(Http2Stream stream, int count, bool isPadding = false)
    {
        if (count == 0)
            return;
        if (!isPadding)
            stream.Uncredited -= count;
        Credit(count);
        if (stream.RemoteEnded || stream.IsAborted || (stream.Credit += count) < StreamWindow / 2)
            return;
        WriteNumber(WindowUpdate, stream.Id, stream.Credit);
        stream.ReceiveWindow += stream.Credit;
        stream.Credit = 0;
    }

    private void Credit(int count)
    {
        if ((_credit += count) < ConnectionWindow / 2)
            return;
        WriteNumber(WindowUpdate, 0, _credit);
        _receiveWindow += _credit;
        _credit = 0;
    }

    // ---- What the client says of itself -----------------------------------------------------------------------

    private void TakeWindowUpdate(int id, ReadOnlySpan<byte> payload)
    {
        Check(payload.Length == 4, Http2Error.FrameSize);
        int more = BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue;
        if (id == 0)
        {
            Check(more != 0, Http2Error.Protocol);
            Check((_sendWindow += more) <= MostWindow, Http2Error.FlowControl);
            return; // what waited leaves at the end of the turn
        }

        Check(id <= _last, Http2Error.Protocol);
        if (more == 0)
        {
            ResetAny(id, Http2Error.Protocol);
        }
        else if (_streams.TryGetValue(id, out Http2Stream? stream))
        {
            if ((stream.SendWindow += more) > MostWindow)
                ResetAny(id, Http2Error.FlowControl);
            else
                Queue(stream);
        }
    }

    private void TakeSettings(byte flags, int id, ReadOnlySpan<byte> payload)
    {
        Check(id == 0, Http2Error.Protocol);
        if ((flags & Ack) != 0)
        {
            Check(payload.IsEmpty && _hasSettings, Http2Error.FrameSize);
            return;
        }

        Check(payload.Length % 6 == 0, Http2Error.FrameSize);
        Noise(1);
        _hasSettings = true;
        for (; !payload.IsEmpty; payload = payload[6..])
        {
            uint value = BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
            switch (BinaryPrimitives.ReadUInt16BigEndian(payload))
            {
                case 1:
                    _encoder.SetClientTable(value);
                    break;
                case 2:
                    Check(value <= 1, Http2Error.Protocol);
                    break;
                case 4:
                    Check(value <= MostWindow, Http2Error.FlowControl);
                    int change = (int)value - _clientWindow;
                    _clientWindow = (int)value;
                    foreach (Http2Stream stream in _streams.Values)
                    {
                        Check((stream.SendWindow += change) <= MostWindow, Http2Error.FlowControl);
                        Queue(stream);
                    }

                    break;
                case 5:
                    Check(value is >= MostFrame and <= 0xFFFFFF, Http2Error.Protocol);
                    _clientFrame = MostFrame; // larger frames would only make the others wait
                    break;
            }
        }

        WriteFrame(Settings, Ack, 0, default);
    }

    // ---- Writing --------------------------------------------------------------------------------------------

    private static void WriteHeader(Span<byte> span, int length, int type, int flags, int id)
    {
        BinaryPrimitives.WriteUInt32BigEndian(span, ((uint)length << 8) | (uint)type);
        span[4] = (byte)flags;
        BinaryPrimitives.WriteInt32BigEndian(span[5..], id);
    }

    private void WriteFrame(int type, int flags, int id, ReadOnlySpan<byte> payload)
    {
        Span<byte> span = _out.GetSpan(FrameHeader + payload.Length);
        WriteHeader(span, payload.Length, type, flags, id);
        payload.CopyTo(span[FrameHeader..]);
        _out.Advance(FrameHeader + payload.Length);
    }

    private void WriteNumber(int type, int id, int number)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, number);
        WriteFrame(type, 0, id, payload);
    }

    /// <summary>The client may send its body: the head that ends the request comes later.</summary>
    public void WriteContinue(int id) => WriteFrame(Headers, EndHeaders, id, [0x08, 3, (byte)'1', (byte)'0', (byte)'0']);

    public void WriteHeaders(int id, int status, ReadOnlySpan<byte> contentType, long length, ReadOnlySpan<byte> others, bool isLast)
    {
        Span<byte> span = _out.GetSpan(FrameHeader + HpackEncoder.MostBytes(contentType.Length) + others.Length);
        int size = _encoder.Write(span[FrameHeader..], status, contentType, length);
        others.CopyTo(span[(FrameHeader + size)..]);
        size += others.Length;
        if (size > MostFrame)
        {
            WriteLongHeaders(id, span.Slice(FrameHeader, size).ToArray(), isLast);
            return;
        }

        WriteHeader(span, size, Headers, isLast ? EndHeaders | EndStream : EndHeaders, id);
        _out.Advance(FrameHeader + size);
    }

    /// <summary>More than a frame holds: the rest follows at once, and nothing comes in between (RFC 9113, 6.10).</summary>
    private void WriteLongHeaders(int id, ReadOnlySpan<byte> block, bool isLast)
    {
        WriteFrame(Headers, isLast ? EndStream : 0, id, block[..MostFrame]);
        for (block = block[MostFrame..]; block.Length > MostFrame; block = block[MostFrame..])
            WriteFrame(Continuation, 0, id, block[..MostFrame]);
        WriteFrame(Continuation, EndHeaders, id, block);
    }

    public void WriteData(Http2Stream stream, ReadOnlySpan<byte> data, bool isLast)
    {
        WriteFrame(Data, isLast ? EndStream : 0, stream.Id, data);
        _moved += data.Length;
        _sendWindow -= data.Length;
        stream.SendWindow -= data.Length;
    }

    /// <summary>The last of a body, and what goes behind it.</summary>
    public void WriteEnd(Http2Stream stream, ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> trailers = stream.Trailers;
        if (trailers.IsEmpty)
        {
            WriteData(stream, data, isLast: true);
            return;
        }

        if (!data.IsEmpty)
            WriteData(stream, data, isLast: false);
        if (trailers.Length > MostFrame)
            WriteLongHeaders(stream.Id, trailers, isLast: true);
        else
            WriteFrame(Headers, EndHeaders | EndStream, stream.Id, trailers);
    }

    /// <summary>Writes a body whole, if it fits in a frame and in what the client is ready to take.</summary>
    public bool TryWriteWhole(Http2Stream stream, ReadOnlySpan<byte> body)
    {
        if (body.Length > _clientFrame || body.Length > _sendWindow || body.Length > stream.SendWindow || (_isFlushing && _out.Length >= MostUnsent))
            return false;
        WriteData(stream, body, isLast: true);
        return true;
    }

    /// <summary>The stream has something to send: it takes its turn among the others.</summary>
    public void Queue(Http2Stream stream)
    {
        if (stream.IsQueued || stream.Waiting == 0 || stream.SendWindow <= 0)
            return;
        stream.IsQueued = true;
        _sending.Enqueue(stream);
    }

    /// <summary>Sends what was written, then what waits, as far as the client and the transport take it.</summary>
    private void Send()
    {
        while (!_isClosed)
        {
            Fill();
            if (_parked.Count > 0 && _held <= MostHeld)
                ServeParked();
            if (_out.Length == 0 || _isFlushing)
                return;
            Flush();
        }
    }

    /// <summary>A frame of each stream that has something to send, one after the other.</summary>
    private void Fill()
    {
        while (_sending.Count > 0 && _sendWindow > 0 && _out.Length < PerTurn)
        {
            Http2Stream stream = _sending.Dequeue();
            stream.IsQueued = false;
            int most = (int)Math.Min(Math.Min(_clientFrame, _sendWindow), stream.SendWindow);
            if (stream.IsAborted || most <= 0)
                continue; // a larger window puts it back
            ReadOnlySpan<byte> next = stream.Next(most, out bool isLast);
            if (isLast)
                WriteEnd(stream, next);
            else
                WriteData(stream, next, isLast: false);
            stream.Sent(next.Length);
            if (isLast)
            {
                if (IsDone(stream))
                    Over(stream);
                continue;
            }

            stream.TellRoom();
            Queue(stream);
        }
    }

    private void Flush()
    {
        if (_isFlushing || _out.Length == 0 || _isClosed)
            return;
        if (_output is IWritesWhole whole)
            whole.WriteWhole(_out.Written);
        else
            _output.Write(_out.Written);
        _out.Release();
        ValueTask<FlushResult> flushing = _output.FlushAsync();
        if (!flushing.IsCompletedSuccessfully)
        {
            _isFlushing = true;
            _ = Follow(flushing);
        }
        else if (flushing.Result.IsCompleted)
        {
            _isOver = true; // the client is gone
        }
    }

    private async Task Follow(ValueTask<FlushResult> flushing)
    {
        bool isGone;
        try
        {
            isGone = (await flushing.ConfigureAwait(false)).IsCompleted;
        }
        catch (Exception)
        {
            isGone = true;
        }

        bool taken = Enter();
        _isFlushing = false;
        _isOver |= isGone;
        TaskCompletionSource? room = _room;
        _room = null;
        Exit(taken);
        room?.TrySetResult();
    }
}
