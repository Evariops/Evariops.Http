using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http2;

/// <summary>
/// A connection of HTTP/2 (RFC 9113). The frames that came together are read in one turn; a handler that does not wait runs in it, and its
/// response leaves with the others of that turn. One that waits goes on wherever it is resumed, and what it does to the connection goes by its <see cref="Lane"/>, as all else.
/// </summary>
internal sealed class Http2Connection
{
    private const int Data = 0, Headers = 1, Priority = 2, RstStream = 3, Settings = 4, PushPromise = 5, Ping = 6, GoAwayFrame = 7, WindowUpdate = 8, Continuation = 9;
    private const byte EndStream = 1, Ack = 1, EndHeaders = 4, Padded = 8, HasPriority = 0x20;

    private const int FrameHeader = 9, MostFrame = 16384;
    private const int MostStreams = 256;
    private const int StreamWindow = 768 * 1024, ConnectionWindow = 1024 * 1024;
    private const int MostBlock = 64 * 1024;            // of the headers of a request, in all its frames, unless they may be larger than half of that
    private const int MostUnsent = 256 * 1024;          // of a client that does not read: nothing more is taken from it
    private const int LeastTurn = 64 * 1024;            // of the bodies that wait, between two flushes
    private const int MostTurn = 256 * 1024;            // the same, for what sends them from where they are: each flush waits for the kernel to have them all
    private const int MostHeld = 1024 * 1024;           // of responses that the client does not take: its next requests wait until it does
    private const int MostNoise = 10_000, NoiseOfReset = 10; // what a client makes this work for without asking for anything...
    private const int NoiseOfLargeHead = 100;                // ... which a head is that is too large, and has to be read all the same
    private const int NoiseForgotten = 100;                  // ... each second of it
    private const long MostWindow = int.MaxValue;
    private const int MostSpare = 32;

    private static ReadOnlySpan<byte> Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

    /// <summary>
    /// Whether a client speaks HTTP/2, by the first bytes that it sends (RFC 9113, 3.3 and 3.4): they were chosen to be no request of HTTP/1.1. Null while they may still become that.
    /// </summary>
    public static bool? IsSpokenBy(in ReadOnlySequence<byte> first)
    {
        scoped ReadOnlySpan<byte> came = first.FirstSpan;
        Span<byte> whole = stackalloc byte[24];
        if (came.Length < Preface.Length && !first.IsSingleSegment)
        {
            int length = (int)Math.Min(first.Length, Preface.Length);
            first.Slice(0, length).CopyTo(whole);
            came = whole[..length];
        }

        return came.Length >= Preface.Length ? came.StartsWith(Preface) : Preface.StartsWith(came) ? null : false;
    }

    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private readonly Router _router;
    private readonly ConnectionWatch _watch;
    private readonly Dictionary<int, Http2Stream> _streams = [];
    private readonly Queue<Http2Stream> _sending = new(); // those that have something to send, and room for it
    private readonly Queue<Http2Stream> _parked = new();  // requests whose client is to take some of its responses first
    private readonly Queue<Http2Stream> _begun = new();   // those that have a body, until all that came is taken: it may be there already
    private long _held;                                   // of these responses, in memory of the connection
    private long _came;                                   // of bodies, that their handlers have not read
    private long _costs;                                  // of the streams themselves, with their heads
    private HeldShare _share;                             // of both, and of what the transport does not take
    private readonly HpackDecoder _decoder = new();
    private readonly KnownHeads _known = new();
    private readonly HpackEncoder _encoder = new();
    private Outbox _out, _sent;                           // what is written, and what leaves meanwhile
    private readonly ITakesPieces? _taker;                // of the bodies, from where they are
    private readonly int _perTurn, _mostData;             // of the bodies that wait, between two flushes, and in a frame
    private readonly Stack<Http2Stream> _spare = new();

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
    private int _blockThen, _blockSeconds; // the timer's: whose they were a second ago, and since when

    public Http2Connection(PipeReader input, PipeWriter output, Router router, ConnectionWatch watch)
    {
        _input = input;
        _output = output;
        _router = router;
        _watch = watch;
        Lane = (output as IHasLane)?.Lane ?? new Lane();
        Lane.Tell(Leaves, GiveUp);
        _taker = watch.PiecesTo(output);
        bool isReadLater = _taker is { ReadsLater: true };
        (_out, _sent) = (new Outbox(isReadLater), new Outbox(isReadLater));
        _perTurn = isReadLater ? MostTurn : LeastTurn;
        _mostData = Math.Min(MostFrame, (_taker?.AtOnce ?? int.MaxValue) - FrameHeader);
        watch.WaitsFor = WaitsFor;
    }

    public ConnectionWatch Watch => _watch;

    /// <summary>Whoever does anything with the connection, or with a stream of it, is in there. What is below it has the same one, if it has any: what is sent there is of the turn that has it sent.</summary>
    public Lane Lane { get; }

    private long _moved, _movedThen;     // bytes of bodies, sent and received
    private int _turns, _turnsThen;      // of frames read
    private int _flushes, _flushesThen;  // of what was written
    private long _leaving;               // of the last of them, until the transport takes it

    /// <summary>
    /// Once a second. The next request, when none runs and no frame came either. Or its client, when a request waits for its body, or a response for the
    /// client's window, and nothing comes. Nothing, when somebody is in the lane: that one looks.
    /// </summary>
    private ConnectionWatch.For WaitsFor()
    {
        if (!Lane.TryEnter(out Lane.Turn turn))
        {
            Lane.Do(static c => c.Look(), this);
            return ConnectionWatch.For.Nothing;
        }

        using (turn)
            return Look();
    }

    private ConnectionWatch.For Look()
    {
        _noise = Math.Max(0, _noise - NoiseForgotten);
        int block = _blockStream;
        _blockSeconds = block != 0 && block == _blockThen ? _blockSeconds + 1 : 0;
        _blockThen = block;
        if (Patience.IsHeadLate(_blockSeconds))
            return ConnectionWatch.For.End;
        bool isStuck = _isFlushing && _flushes == _flushesThen;
        _flushesThen = _flushes;
        if (isStuck)
            CountKernel();
        if (_streams.Count == 0)
        {
            bool came = _turns != _turnsThen;
            _turnsThen = _turns;
            return isStuck ? ConnectionWatch.For.Room : came ? ConnectionWatch.For.Nothing : ConnectionWatch.For.Request;
        }

        ConnectionWatch.For waited = LookAtStreams();
        if (_isStopping)
            TellStreamsToStop(); // some may have become WebSockets since
        bool hasMoved = _moved != _movedThen;
        _movedThen = _moved;
        return hasMoved ? ConnectionWatch.For.Nothing : isStuck ? ConnectionWatch.For.Room : waited;
    }

    private const int MostLinger = 5; // seconds

    /// <summary>
    /// Ends the streams whose clients are late, and no other: those that do not end their side once their response has left, all of it (RFC 9113, 8.1); those whose body does not come, or byte after byte;
    /// those that leave their response to a server that has little room left; and WebSockets that do not answer. Gives what the others wait for of their client.
    /// </summary>
    private ConnectionWatch.For LookAtStreams()
    {
        var waited = ConnectionWatch.For.Nothing;
        List<Http2Stream>? late = null;
        foreach (Http2Stream stream in _streams.Values)
        {
            if (stream.IsServed && stream.IsSent ? ++stream.Lingered > MostLinger : stream.IsLate() || stream.HasVanished())
                (late ??= []).Add(stream);
            else if (stream.Waiting > 0)
                waited = ConnectionWatch.For.Room;
            else if (stream.WaitsForBody && waited == ConnectionWatch.For.Nothing)
                waited = ConnectionWatch.For.More;
        }

        foreach (Http2Stream stream in late ?? [])
        {
            if (!_streams.TryGetValue(stream.Id, out Http2Stream? now) || now != stream)
                continue; // it ended with one of those before: the handler of that one goes on in here
            if (stream.IsServed && stream.IsSent)
            {
                Reset(stream, Http2Error.None);
                Over(stream);
            }
            else
            {
                GiveUp(stream, Http2Error.Cancel);
            }
        }

        return waited;
    }

    /// <summary>For the end of a stream that its client keeps waiting, or that there is no memory for. Its handler learns it.</summary>
    public void GiveUp(Http2Stream stream, Http2Error error)
    {
        WriteNumber(RstStream, stream.Id, (int)error);
        _streams.Remove(stream.Id);
        Drop(stream);
    }

    // ---- Who is in the lane ---------------------------------------------------------------------------------

    private bool _serves; // in the lane: whether who is there serves the connection, and has nobody wait behind him: he may run a handler. Another is in the middle of one himself, and has others do so

    /// <summary>Whoever was in the lane leaves it: what was written leaves with him.</summary>
    private void Leaves(bool again)
    {
        Send();
        GiveHeadBack();
        _serves = false;
    }

    /// <summary>In the lane: who waits for that goes on, before this returns if he may do so here.</summary>
    public void Raise(Signal signal)
    {
        if (!signal.TryHoldBack())
            return;
        if (!_serves)
        {
            signal.GoOn(here: false);
            return;
        }

        using (Lane.LetHandlersIn())
            signal.GoOn(here: true);
    }

    /// <summary>The same, in vain: it is told so.</summary>
    public void GiveUp(Signal signal)
    {
        if (!signal.IsAwaited)
            return;
        if (!_serves)
        {
            signal.Fail(Http2Stream.Aborted());
            return;
        }

        using (Lane.LetHandlersIn())
            signal.Fail(Http2Stream.Aborted(), here: true);
    }

    // The memory of a head goes from one request to the next, as long as there is one: most are answered before the next is read. Nothing is kept by a connection that waits

    private Head? _head;

    public Head RentHead()
    {
        if (_head is not { } head)
            return Head.Rent();
        _head = null;
        return head;
    }

    public void ReturnHead(Head head)
    {
        if (_head is not null || !head.IsWorthKeeping)
        {
            head.Return();
            return;
        }

        head.Clear();
        _head = head;
    }

    private void GiveHeadBack()
    {
        if (_head is not { } head)
            return;
        _head = null;
        head.Return();
    }

    // ---- Reading --------------------------------------------------------------------------------------------

    public async Task RunAsync()
    {
        try
        {
            using (await Lane.ComeInAsync())
                Begin();
            while (true)
            {
                ValueTask<ReadResult> reading = _input.ReadAsync();
                if (!reading.IsCompleted)
                    _watch.Waits(!_hasSettings ? ConnectionWatch.For.Head : ConnectionWatch.For.Nothing); // then see WaitsFor
                ReadResult read = await reading.ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = read.Buffer;
                using (await Lane.ComeInAsync())
                    TakeTurn(ref buffer, read.IsCanceled);
                _input.AdvanceTo(buffer.Start, buffer.End);
                if (_isFlushing && (_out.Length > MostUnsent || _isOver) && await RoomAsync().ConfigureAwait(false) is { } room)
                {
                    _watch.WaitsForRoom(0);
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
            using (await Lane.ComeInAsync())
                End();
            if (await RoomAsync().ConfigureAwait(false) is { } left)
            {
                // What is being sent is over before whoever has the transport next says anything there: it has one thing sent at a time. A client that takes none of it is waited for as any
                _watch.WaitsForRoom(0);
                await left.ConfigureAwait(false);
                _watch.Waits(ConnectionWatch.For.Nothing);
            }
        }
    }

    private void Begin()
    {
        Span<byte> settings = stackalloc byte[24];
        WriteSetting(settings, 3, MostStreams);
        WriteSetting(settings[6..], 4, StreamWindow);
        WriteSetting(settings[12..], 6, (uint)_watch.Limits.MaxRequestHeadersTotalSize);
        WriteSetting(settings[18..], 8, 1); // WebSockets are served too (RFC 8441)
        WriteFrame(Settings, 0, 0, settings);
        WriteNumber(WindowUpdate, 0, ConnectionWindow - 65535);
    }

    private static void WriteSetting(Span<byte> span, ushort id, uint value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(span, id);
        BinaryPrimitives.WriteUInt32BigEndian(span[2..], value);
    }

    /// <summary>The connection is over: so is whatever still waits for it.</summary>
    private void End()
    {
        _isOver = _isClosed = true;
        foreach (Http2Stream stream in _streams.Values.ToArray())
        {
            _streams.Remove(stream.Id);
            Drop(stream);
        }

        while (_parked.TryDequeue(out Http2Stream? stream) || _begun.TryDequeue(out stream))
            Recycle(stream);
        _block?.Release();
        _out.GiveUp(_isFlushing ? _sent : null);
        _share.TryHold(0);
        _isShareOver = true; // handlers that go on hold nothing more
    }

    /// <summary>Reads the frames that came, and serves what they ask.</summary>
    private void TakeTurn(ref ReadOnlySequence<byte> buffer, bool stops)
    {
        _serves = true;
        _turns++;
        try
        {
            if (stops)
                Stop();
            if (_hasPreface || TakePreface(ref buffer))
                TakeFrames(ref buffer);
            ServeBegun();
        }
        catch (Http2Exception e)
        {
            Fail(e.Error);
        }
        catch (HeaderBlockException)
        {
            Fail(Http2Error.Compression);
        }
    }

    /// <summary>What is over once the client has read enough of what it was sent, or null: it has.</summary>
    private async ValueTask<Task?> RoomAsync()
    {
        using (await Lane.ComeInAsync())
            return _isFlushing ? (_room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : null;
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

    /// <summary>
    /// Tells the client why the connection ends. It has time to read that, but for one that abuses the server: what it goes on sending would fill the kernel's memory meanwhile, for all of those that do so.
    /// </summary>
    private void Fail(Http2Error error)
    {
        WriteGoAway(error);
        _watch.ClientStillSends = error != Http2Error.EnhanceYourCalm;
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
        byte[] payload = Arrays.Shared.Rent(length);
        try
        {
            buffer.Slice(FrameHeader, length).CopyTo(payload);
            Take(header[3], header[4], BinaryPrimitives.ReadInt32BigEndian(header[5..]) & int.MaxValue, payload.AsSpan(0, length));
        }
        finally
        {
            Arrays.Shared.Return(payload);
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
        _block ??= new PooledBuffer();
        WriteBlock(payload);
    }

    /// <summary>Headers that come in several frames: until the last, they are kept.</summary>
    private void WriteBlock(ReadOnlySpan<byte> payload)
    {
        _block!.Write(payload);
        if (_block.Length > Math.Max(MostBlock, 2 * _watch.Limits.MaxRequestHeadersTotalSize))
            throw new Http2Exception(Http2Error.EnhanceYourCalm, "The headers are too large.");
        if (!Counts(0))
            throw new Http2Exception(Http2Error.EnhanceYourCalm, "There is no memory left for headers that do not come whole.");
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
        Noise(payload.IsEmpty ? NoiseOfReset : 1); // of a byte each, they would cost the client little and this one much
        WriteBlock(payload);
        if ((flags & EndHeaders) == 0)
            return;
        _blockStream = 0;
        TakeBlock(id, _blockEndsStream, _block!.Written);
        _block.Release();
        Counts(0);
    }

    private void TakeBlock(int id, bool ends, ReadOnlySpan<byte> block)
    {
        if (_streams.TryGetValue(id, out Http2Stream? open))
        {
            open.ExpectTrailers();
            _decoder.Decode(block, open);
            if (open.AreTrailersTooLarge)
                Noise(NoiseOfLargeHead); // whoever reads the body is told, and answers for this request alone
            if (!ends || (open.AreTrailersTooLarge && open.IsSocket) || !open.IsValid() || !open.Receive(default, isLast: true))
                ResetAny(id, Http2Error.Protocol);
            else
                SeeWhetherDone(id);
            return;
        }

        Http2Stream stream = _spare.TryPop(out Http2Stream? spare) ? spare : new Http2Stream(this);
        stream.Begin(id, _clientWindow, StreamWindow, ends);
        uint version = _decoder.Version;
        bool isValid = _known.TryTell(block, ends, version, stream);
        if (!isValid)
        {
            _decoder.Decode(block, stream);
            isValid = stream.IsValid();
            if (isValid && version == _decoder.Version)
                _known.Read(block, ends, version, stream);
        }

        if (stream.IsHeadTooLarge)
            Noise(NoiseOfLargeHead);
        else if (_noise > 0)
            _noise--;
        if (!isValid)
            Refuse(stream, Http2Error.Protocol);
        else if (_streams.Count >= MostStreams || _isStopping || !Counts(stream.Cost))
            Refuse(stream, Http2Error.RefusedStream);
        else if (_held > MostHeld || _parked.Count > 0)
            Park(stream);
        else if (ends)
            Serve(stream);
        else
            Begin(stream);
    }

    /// <summary>
    /// The body of a request most often comes right behind its head: its handler would begin, wait for it, and go on a moment later, and it costs less to take the body first. Nor does the handler of a request that is given up
    /// by then ever begin.
    /// </summary>
    private void Begin(Http2Stream stream)
    {
        Keep(stream);
        _begun.Enqueue(stream);
    }

    /// <summary>All that came is taken.</summary>
    private void ServeBegun()
    {
        while (!_isOver && _begun.Count > 0)
            ServeFirst();
    }

    private void ServeFirst()
    {
        Http2Stream stream = _begun.Dequeue();
        if (stream.IsAborted)
            Recycle(stream); // given up meanwhile
        else if (_held > MostHeld || _parked.Count > 0)
            _parked.Enqueue(stream);
        else
            Serve(stream);
    }

    /// <summary>
    /// A response is written whole, whether its client takes it or not: one that asked for the largest again and again, and took none, had the server
    /// hold 256 of them for each of its connections. Its body may come meanwhile, within its window.
    /// </summary>
    private void Park(Http2Stream stream)
    {
        Keep(stream);
        _parked.Enqueue(stream);
    }

    /// <summary>The stream lasts longer than the frame that began it: others come meanwhile.</summary>
    private void Keep(Http2Stream stream)
    {
        stream.IsKept = true;
        _streams.Add(stream.Id, stream);
        CountCost(stream);
    }

    /// <summary>Once, however many times this is called: it may have been counted already, and its cost be another by now.</summary>
    private void CountCost(Http2Stream stream)
    {
        _costs -= stream.Counted;
        _costs += stream.Counted = stream.Cost;
    }

    /// <summary>The client took enough: its requests that wait are served, for as long as it holds. Each is called before the next is looked at, for what it holds to count.</summary>
    private void ServeParked()
    {
        if (!_serves)
        {
            if (!_isServerCalled)
                ThreadPool.UnsafeQueueUserWorkItem(static c => _ = c.ComeToServeAsync(), this, preferLocal: false);
            _isServerCalled = true;
            return;
        }

        while (_held <= MostHeld && !_isOver && _parked.TryDequeue(out Http2Stream? stream))
        {
            if (stream.IsAborted)
                Recycle(stream); // given up meanwhile
            else
                Serve(stream);
        }
    }

    private bool _isServerCalled; // a thread that may serve them is on its way

    /// <summary>For who is in the middle of something else: another thread serves them, as it leaves the lane.</summary>
    private async Task ComeToServeAsync()
    {
        using (await Lane.ComeInAsync())
            (_serves, _isServerCalled) = (true, false);
    }

    /// <summary>For a stream: so many more bytes of its response are to wait in memory of the connection. False: there is no room for them.</summary>
    public bool TryHold(long bytes)
    {
        if (!Counts(bytes))
            return false;
        _held += bytes;
        return true;
    }

    /// <summary>So many bytes of its response wait no longer.</summary>
    public void HoldsNoMore(long bytes)
    {
        if (bytes == 0)
            return;
        _held -= bytes;
        Counts(0);
    }

    /// <summary>The same for the body of its request, until whoever serves it has read it.</summary>
    public bool TryKeep(long bytes)
    {
        if (!Counts(bytes))
            return false;
        _came += bytes;
        return true;
    }

    public void KeepsNoMore(long bytes)
    {
        if (bytes == 0)
            return;
        _came -= bytes;
        Counts(0);
    }

    private bool _isShareOver;

    /// <summary>What there is now, and so many bytes more. False: there is no room for those.</summary>
    private bool Counts(long more) => _isShareOver || _share.TryHold(_held + _came + _leaving + _costs + (_block?.Length ?? 0) + more);

    private void Refuse(Http2Stream stream, Http2Error error)
    {
        WriteNumber(RstStream, stream.Id, (int)error);
        Recycle(stream);
        Noise(NoiseOfReset);
    }

    /// <summary>By who serves the connection (<see cref="_serves"/>), and no other.</summary>
    private void Serve(Http2Stream stream)
    {
        ValueTask served = default;
        Exception? error = null;
        bool isDone;
        using (Lane.LetHandlersIn())
        {
            try
            {
                served = Call(stream);
            }
            catch (Exception e)
            {
                error = e;
            }

            isDone = served.IsCompletedSuccessfully; // as seen now: another thread may have written its response, and that was left before this
        }

        if (isDone)
        {
            served.GetAwaiter().GetResult(); // it may serve again from then on
            if (Lane.HasLeft)
                Lane.DoLeft();
            if (Complete(stream, error))
            {
                if (_out.Length >= _perTurn)
                    Flush();
                return;
            }
        }

        if (stream.IsAborted)
            CountCost(stream); // it was given up, and its handler goes on
        else if (!stream.IsKept)
            Keep(stream);

        if (isDone)
            return;
        using (Lane.LetHandlersIn()) // it may be done by now, and what it has left is before that
            stream.Follow(served);
    }

    private ValueTask Call(Http2Stream stream)
    {
        if (stream.IsHeadTooLarge)
            stream.Respond(431);
        else if (stream.IsTargetTooLong)
            stream.Respond(414);
        else
            return _watch.Serve(_router, stream);
        return default;
    }

    /// <summary>A handler that waited is done (<see cref="StreamExchange.Follow"/>). What it has left is before that.</summary>
    public void HandlerIsDone(Http2Stream stream, Exception? error)
    {
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                IsDone(stream, error);
            return;
        }

        stream.Failure = error;
        Lane.Do(static s => s.IsDoneHere(), stream);
    }

    public void IsDone(Http2Stream stream, Exception? error)
    {
        try
        {
            Complete(stream, error);
        }
        catch (Exception e)
        {
            GiveUp(e);
        }
    }

    /// <summary>
    /// Something failed that is no failure of a handler, where nobody is there to catch it: this runs as a thread of the pool, or a ring, goes on with what waited. It ends the connection, as it does when that happens while
    /// its frames are read, and nothing else: what is thrown there ends the process.
    /// </summary>
    public void GiveUp(Exception error)
    {
        _isOver = true;
        _watch.Observer.Tell(error, null, _watch.Client);
        _watch.Abort(CutReasons.NoWay);
    }

    /// <summary>The handler is done. True when the stream is over too: nothing of its response waits.</summary>
    private bool Complete(Http2Stream stream, Exception? error)
    {
        stream.IsServed = true;
        if (error is not null)
            _watch.Observer.Failed(error = stream.CauseOf(error), stream, stream.Client);
        stream.EndTurn();
        stream.End(error);
        if (stream.IsWatched)
        {
            _watch.Observer.End(stream, error);
            stream.EndTurn(); // for who was told
        }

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
        _costs -= stream.Counted;
        stream.Counted = 0;
        Counts(0);
        if (!stream.IsQueued && !stream.IsLost && _spare.Count < MostSpare)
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

        if (!stream.IsServed && !TryKeep(payload.Length))
        {
            Credit(length);
            ResetAny(id, Http2Error.EnhanceYourCalm);
            return;
        }

        _moved += payload.Length;
        stream.Uncredited += payload.Length;
        if (payload.Length < length)
            Read(stream, length - payload.Length, isPadding: true);
        bool isKept = !stream.IsServed;
        if (!stream.Receive(payload, isLast))
        {
            KeepsNoMore(isKept ? payload.Length : 0); // it took none of it
            ResetAny(id, Http2Error.Protocol);
        }
        else if (isLast && _begun.TryPeek(out Http2Stream? first) && first == stream)
            ServeFirst(); // its body is there, all of it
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
        int window = -1, largest = -1; // the last of the frame, which holds, and the largest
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
                    window = (int)value;
                    largest = Math.Max(largest, window);
                    break;
                case 5:
                    Check(value is >= MostFrame and <= 0xFFFFFF, Http2Error.Protocol);
                    _clientFrame = MostFrame; // larger frames would only make the others wait
                    break;
            }
        }

        if (window >= 0)
            SetWindows(window, largest);
        WriteFrame(Settings, Ack, 0, default);
    }

    /// <summary>
    /// What a frame says of the windows, for all the streams at once. It may say it thousands of times: to go through the streams for each took the server a hundred times as long as to read the frame.
    /// </summary>
    /// <param name="last">What holds from now on.</param>
    /// <param name="largest">What none of the streams may have been too large with, though it held for no time.</param>
    private void SetWindows(int last, int largest)
    {
        int change = last - _clientWindow, most = largest - _clientWindow;
        _clientWindow = last;
        foreach (Http2Stream stream in _streams.Values)
        {
            Check(stream.SendWindow + most <= MostWindow, Http2Error.FlowControl);
            stream.SendWindow += change;
            Queue(stream);
        }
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

    /// <summary>The number of a type that its responses had before, or below 0 (<see cref="HpackEncoder.TypeOf"/>).</summary>
    public int TypeOf(ReadOnlySpan<byte> contentType) => _encoder.TypeOf(contentType);

    /// <summary>A whole response that is short, its head and its body by one stroke.</summary>
    public void WriteShort(Http2Stream stream, int status, ReadOnlySpan<byte> contentType, int type, ReadOnlySpan<byte> body)
    {
        Span<byte> span = _out.GetSpan(2 * FrameHeader + HpackEncoder.MostBytes(contentType.Length) + body.Length);
        int size = _encoder.Write(span[FrameHeader..], status, contentType, type, body.Length, Clock.Now), id = stream.Id;
        WriteHeader(span, size, Headers, EndHeaders, id);
        Span<byte> rest = span[(FrameHeader + size)..];
        WriteHeader(rest, body.Length, Data, EndStream, id);
        body.CopyTo(rest[FrameHeader..]);
        _out.Advance(2 * FrameHeader + size + body.Length);
        Moved(stream, body.Length);
    }

    /// <summary>The head of a response, or what goes behind its body.</summary>
    public void WriteHeaders(int id, int status, ReadOnlySpan<byte> contentType, long length, ReadOnlySpan<byte> others, bool isLast)
    {
        Span<byte> span = _out.GetSpan(FrameHeader + HpackEncoder.MostBytes(contentType.Length) + others.Length);
        int size = _encoder.Write(span[FrameHeader..], status, contentType, length, Clock.Now);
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

    /// <summary>A piece of a body, that is copied.</summary>
    public void WriteData(Http2Stream stream, ReadOnlySpan<byte> data, bool isLast)
    {
        WriteFrame(Data, isLast ? EndStream : 0, stream.Id, data);
        Moved(stream, data.Length);
    }

    /// <summary>A piece of a body, that stays where it is until it has left. A small one is copied: gives whether it was not.</summary>
    public bool ShowData(Http2Stream stream, ReadOnlyMemory<byte> data, bool isHeld, bool isLast)
    {
        if (data.Length < Unsent.WorthShowing)
        {
            WriteData(stream, data.Span, isLast);
            return false;
        }

        WriteHeader(_out.GetSpan(FrameHeader), data.Length, Data, isLast ? EndStream : 0, stream.Id);
        _out.Advance(FrameHeader);
        _out.Show(data, isHeld);
        Moved(stream, data.Length);
        return true;
    }

    private void Moved(Http2Stream stream, int length)
    {
        _moved += length;
        _sendWindow -= length;
        stream.SendWindow -= length;
    }

    /// <summary>What goes behind a body, or its end alone.</summary>
    public void WriteEnd(Http2Stream stream)
    {
        ReadOnlySpan<byte> trailers = stream.Trailers;
        if (trailers.IsEmpty)
        {
            WriteData(stream, default, isLast: true);
            return;
        }

        if (trailers.Length > MostFrame)
            WriteLongHeaders(stream.Id, trailers, isLast: true);
        else
            WriteFrame(Headers, EndHeaders | EndStream, stream.Id, trailers);
    }

    /// <summary>Whether a body may be written whole at once: it fits in a frame, and in what the client is ready to take.</summary>
    public bool MayWriteWhole(Http2Stream stream, int length) =>
        length <= _clientFrame && length <= _sendWindow && length <= stream.SendWindow && (!_isFlushing || _out.Length < MostUnsent);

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
            if (_isFlushing)
                return;
            if (_out.Length == 0)
            {
                if (_out.IsHolding)
                    HoldsNoMore(_out.HasLeft()); // of streams that are over: what was shown of them left before
                return;
            }

            Flush();
        }
    }

    /// <summary>A frame of each stream that has something to send, one after the other.</summary>
    private void Fill()
    {
        while (_sending.Count > 0 && _sendWindow > 0 && _out.Length < _perTurn)
        {
            Http2Stream stream = _sending.Dequeue();
            stream.IsQueued = false;
            int most = (int)Math.Min(Math.Min(Math.Min(_clientFrame, _mostData), _sendWindow), stream.SendWindow);
            if (stream.IsAborted || most <= 0)
                continue; // a larger window puts it back
            bool isLast = stream.SendNext(most);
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
        (_out, _sent) = (_sent, _out);
        ValueTask<FlushResult> flushing = _sent.SendAsync(_output, _taker);
        if (!flushing.IsCompletedSuccessfully)
        {
            _isFlushing = true;
            _flushes++;
            _leaving = _sent.Held + HeldShare.OfKernelWith(_taker is { ReadsLater: true } && _sent.Length >= _taker.Worth ? _sent.Length : 0);
            if (!Counts(0))
                _watch.Cut(CutReasons.NoMemory);
            _flushing = flushing.ConfigureAwait(false).GetAwaiter();
            if (_flushing.IsCompleted)
                HasLeft();
            else
                _flushing.UnsafeOnCompleted(_hasLeft ??= HasLeft); // not in the context of the handler that may be writing here: others are served there
        }
        else
        {
            _isOver |= flushing.Result.IsCompleted; // the client is gone
            HoldsNoMore(_sent.HasLeft());
        }
    }

    /// <summary>For a stream: what has it to do with its memory, once that has left.</summary>
    public Outbox Leaving => _out;

    private ConfiguredValueTaskAwaitable<FlushResult>.ConfiguredValueTaskAwaiter _flushing;
    private Action? _hasLeft;

    /// <summary>What was being sent has left, or never will.</summary>
    private void HasLeft()
    {
        bool isGone;
        try
        {
            isGone = _flushing.GetResult().IsCompleted;
        }
        catch (Exception e)
        {
            isGone = true;
            if (!HttpEngine.IsEnd(e))
            {
                _watch.Observer.Tell(e, null, _watch.Client);
                _watch.Abort(CutReasons.NoWay); // a client that is still there would wait for what will not come
            }
        }

        bool isAlone = !Lane.IsHere; // else whoever sends it goes on
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
            {
                _serves |= isAlone;
                HasLeft(isGone);
            }
        }
        else if (isGone)
        {
            Lane.Do(static c => c.HasLeft(isGone: true), this);
        }
        else
        {
            Lane.Do(static c => c.HasLeft(isGone: false), this);
        }
    }

    private void HasLeft(bool isGone)
    {
        _isFlushing = false;
        _leaving = 0;
        HoldsNoMore(_sent.HasLeft());
        Counts(0);
        _isOver |= isGone;
        _room?.TrySetResult();
        _room = null;
    }

    /// <summary>
    /// What leaves has waited for a second: it is for the client, and not for its turn. What the kernel holds counts from here on, if it did not (<see cref="HeldShare.OfKernelWith"/>).
    /// </summary>
    private void CountKernel()
    {
        _leaving = _sent.Held + HeldShare.OfKernel;
        if (!Counts(0))
            _watch.Cut(CutReasons.NoMemory);
    }
}
