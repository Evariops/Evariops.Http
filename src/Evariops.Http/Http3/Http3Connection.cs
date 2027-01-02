using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;
using static Evariops.Http.Hosting.ConnectionWatch;

namespace Evariops.Http.Http3;

/// <summary>
/// A connection of HTTP/3 (RFC 9114). QUIC has cut it into streams already, each of which is served by itself: what is here is what they have in common,
/// the streams that say how the connection goes, and its end.
/// </summary>
internal sealed class Http3Connection
{
    /// <summary>The streams of a client at a time: its requests, and those that each connection has beside.</summary>
    public const int MostRequests = 256, MostOthers = 8;

    private const int MostHeld = 1024 * 1024;                // of responses that the client does not take: its next requests wait until it does
    private const int MostNoise = 10_000, NoiseOfReset = 10; // what a client makes this work for without asking for anything...
    private const int NoiseForgotten = 100;                  // ... each second of it
    private const int MostPayload = 4096;                    // of a frame that says how the connection goes
    private const int MostSpare = 32;
    private const int ForItsEnd = 5;                         // seconds, for a client that was told to leave to do so

    // On a stream of the server that no other precedes. Its table of headers has no room, which is what a client believes unless it is told otherwise
    private static byte[] SettingsOf(HttpServerLimits limits)
    {
        Span<byte> most = stackalloc byte[Varint.MostBytes];
        most = most[..Varint.Write(most, limits.MaxRequestHeadersTotalSize)];
        return
        [
            0x00, (byte)Http3Frame.Settings, (byte)(1 + most.Length + 2),
            0x06, .. most, // MAX_FIELD_SECTION_SIZE
            0x08, 1,       // ENABLE_CONNECT_PROTOCOL: WebSockets are served too (RFC 9220)
        ];
    }

    private readonly IQuicConnection _quic;
    private readonly Router _router;
    private readonly ConnectionWatch _watch;

    // What follows is for who is in the lane
    private readonly Dictionary<long, Http3Stream> _streams = [];
    private readonly Stack<Http3Stream> _spare = new();
    private readonly Queue<TaskCompletionSource> _parked = new(); // requests whose client is to take some of its responses first
    private long _next, _nextThen; // the lowest stream that the client has not begun
    private long _firstRefused;
    private bool _isStopping, _isOver;
    private int _lingered;
    private int _known;            // the streams that a client has one of, by their type
    private Task _told = Task.CompletedTask;
    private IQuicStream? _control;

    private const int OfStream = 8 * 1024; // that one costs by itself, with what QUIC has of it

    private readonly KnownHeads _heads = new();

    public ConnectionWatch Watch => _watch;

    /// <summary>Who does something with the connection, or with the response of one of its streams, is in there (<see cref="IQuicConnection.Lane"/>).</summary>
    public Lane Lane { get; }

    private long _held; // of the responses, in memory of the connection
    private long _costs; // of the streams themselves, with their heads
    private int _noise, _isClosing;

    public Http3Connection(IQuicConnection quic, Router router, ConnectionWatch watch)
    {
        _quic = quic;
        Lane = quic.Lane;
        _router = router;
        _watch = watch;
        watch.IsTls = true; // there is no HTTP/3 without
        watch.WaitsFor = WaitsFor;
        watch.Ends = () => Lane.Do(static c => c.Stop(), this);
    }

    /// <summary>
    /// Once a second. Each stream looks after itself; the connection waits for a request when none runs, nor came. One that was told to end is for its
    /// client to close: closed by the server, it would lose the end of the last responses, that the client has and did not read yet.
    /// </summary>
    private For WaitsFor()
    {
        if (Volatile.Read(ref _noise) is > 0 and int noise)
            Interlocked.Add(ref _noise, -Math.Min(noise, NoiseForgotten));
        if (!Lane.TryEnter(out Lane.Turn turn))
        {
            Lane.Do(static c => c.Look(), this); // by who is there
            return For.Nothing;
        }

        using (turn)
            return Look();
    }

    private For Look()
    {
        foreach (Http3Stream stream in _streams.Values) // whoever waits there goes on elsewhere: none is over before this is
        {
            if (_isStopping)
                stream.TellStop(); // it may have become a WebSocket since
            stream.Look();
        }

        if (_isStopping && _streams.Count == 0 && ++_lingered > ForItsEnd)
            Fail(Http3Error.None);
        bool came = _next != _nextThen;
        _nextThen = _next;
        return came || _streams.Count > 0 ? For.Nothing : For.Request;
    }

    // ---- Its beginning and its end --------------------------------------------------------------------------

    public async Task RunAsync()
    {
        _watch.Begins();
        try
        {
            Lane.Do(static c => c.Tell(SettingsOf(c._watch.Limits)), this);
            while (await _quic.AcceptAsync().ConfigureAwait(false) is { } stream)
            {
                if (!_watch.IsHere)
                    await _watch.ComeBackAsync().ConfigureAwait(false);
                if (!stream.IsBidirectional)
                {
                    _ = FollowAsync(stream);
                    continue;
                }

                Http3Stream? request;
                using (await Lane.EnterAsync(Claim.OfConnection))
                    request = Take(stream);
                _ = request is null ? RefuseAsync(stream) : ServeAsync(request);
            }
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
        }
        finally
        {
            Lane.Do(static c => c.End(), this);
        }
    }

    /// <summary>The connection is over: so is whatever still waits for it.</summary>
    private void End()
    {
        _isOver = true;
        foreach (Http3Stream stream in _streams.Values)
            stream.Reset(Http3Error.RequestCancelled);
        while (_parked.TryDequeue(out TaskCompletionSource? parked))
            parked.TrySetResult();
    }

    /// <summary>The server stops, or nothing was asked for long: the client begins no more requests here, those that run are answered.</summary>
    private void Stop()
    {
        bool tells = !_isStopping;
        if (tells)
            _firstRefused = _next;
        _isStopping = true;
        foreach (Http3Stream stream in _streams.Values)
            stream.TellStop();
        if (!tells)
            return;
        var frame = new byte[2 + Varint.MostBytes];
        int size = Varint.Write(frame.AsSpan(2), _firstRefused);
        frame[0] = (byte)Http3Frame.GoAway;
        frame[1] = (byte)size;
        Tell(frame.AsMemory(0, 2 + size));
    }

    /// <summary>Ends the connection, for the first of the reasons that it is given.</summary>
    public void Fail(Http3Error error)
    {
        if (Interlocked.Exchange(ref _isClosing, 1) == 0)
            _quic.Close((long)error);
    }

    /// <summary>Something failed that is no client's doing. It is told of, and the connection ends: nobody knows what is left of it, and its client would wait for ever.</summary>
    public void Break(Exception e)
    {
        _watch.Observer.Tell(e, null, _watch.Client);
        Fail(Http3Error.InternalError);
    }

    /// <summary>What a client makes this work for without asking for anything.</summary>
    public void Noise(int level)
    {
        if (Interlocked.Add(ref _noise, level) > MostNoise)
            Fail(Http3Error.ExcessiveLoad);
    }

    /// <summary>The client gave up what it had asked.</summary>
    public void GivenUp() => Noise(NoiseOfReset);

    /// <summary>Writes to the stream that says how the connection goes, one after the other.</summary>
    private void Tell(ReadOnlyMemory<byte> bytes) => _told = TellAsync(_told, bytes);

    private async Task TellAsync(Task before, ReadOnlyMemory<byte> bytes)
    {
        await before.ConfigureAwait(false);
        try
        {
            _control ??= await _quic.OpenAsync().ConfigureAwait(false);
            ValueTask writing;
            using (await Lane.EnterAsync(Claim.OfConnection))
                writing = _control.WriteAsync(new QuicPiece(bytes));
            await writing.ConfigureAwait(false);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
            // The connection is over, which is seen elsewhere
        }
        catch (Exception e)
        {
            Break(e);
        }
    }

    // ---- Requests -------------------------------------------------------------------------------------------

    /// <summary>A stream of the client, for as long as its request runs. Null: the server had begun to stop.</summary>
    private Http3Stream? Take(IQuicStream quic)
    {
        if (_isOver || (_isStopping && quic.Id >= _firstRefused) || !TryAdd(ref _costs, OfStream))
            return null;
        Http3Stream stream = _spare.TryPop(out Http3Stream? spare) ? spare : new Http3Stream(this);
        stream.Begin(quic);
        stream.Cost = OfStream;
        _streams.Add(quic.Id, stream);
        _next = Math.Max(_next, quic.Id + 4);
        return stream;
    }

    /// <summary>Has a request be that of a head which came before (<see cref="KnownHeads.TryTell"/>).</summary>
    public bool TryTell(ReadOnlySpan<byte> block, bool ends, Http3Stream request) => _heads.TryTell(block, ends, version: 0, request);

    /// <summary>A head was read, that is one of a request.</summary>
    public void Read(ReadOnlySpan<byte> block, bool ends, Http3Stream request) => _heads.Read(block, ends, version: 0, request);

    private async Task RefuseAsync(IQuicStream stream)
    {
        using (await Lane.EnterAsync(Claim.OfConnection))
        {
            stream.AbortRead((long)Http3Error.RequestRejected); // which it may ask again elsewhere
            stream.AbortWrite((long)Http3Error.RequestRejected);
        }

        await EndAsync(stream).ConfigureAwait(false);
    }

    private async ValueTask EndAsync(IQuicStream stream)
    {
        try
        {
            ValueTask disposing;
            using (await Lane.EnterAsync(Claim.OfConnection))
                disposing = stream.DisposeAsync();
            await disposing.ConfigureAwait(false);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
        }
        catch (Exception e)
        {
            Break(e);
        }
    }

    private async Task ServeAsync(Http3Stream stream)
    {
        var claim = new Claim(stream.Turns);
        bool isRequest = false;
        try
        {
            isRequest = await stream.ReadHeadAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            stream.Reset(Http3Error.InternalError);
            Break(e);
        }

        if (!isRequest)
        {
            Noise(NoiseOfReset);
            End(stream, null);
            return;
        }

        if (stream.HeadSize > 1024)
        {
            using (await Lane.EnterAsync(claim))
                stream.Cost += TryAdd(ref _costs, stream.HeadSize) ? stream.HeadSize : 0; // else, it is served all the same: it is there already
        }

        ValueTask served = default;
        Exception? error = null;
        try
        {
            await Lane.OutAsync(); // somebody else may have gone on with this, who was in the lane
            served = IsFull ? ServeLaterAsync(stream) : Serve(stream);
        }
        catch (Exception e)
        {
            error = e;
        }

        if (served.IsCompletedSuccessfully)
        {
            served.GetAwaiter().GetResult(); // it may serve again from then on
            HandlerIsDone(stream, error);
        }
        else
        {
            stream.Follow(served); // what this has is not kept for as long as a handler waits
        }
    }

    /// <summary>A handler is done (<see cref="StreamExchange.Follow"/>). What it has left is before the end of its request.</summary>
    public void HandlerIsDone(Http3Stream stream, Exception? error)
    {
        try
        {
            if (error is not null)
                _watch.Observer.Failed(error = stream.CauseOf(error), stream, stream.Client);
            stream.EndTurn();
            End(stream, error);
        }
        catch (Exception e)
        {
            Break(e); // nobody is there to catch it: what is thrown where a handler has ended ends the process
        }
    }

    private void End(Http3Stream stream, Exception? error)
    {
        if (Lane.TryEnter(out Lane.Turn turn))
        {
            using (turn)
                EndHere(stream, error);
            return;
        }

        stream.Failure = error;
        Lane.Do(static s => s.EndHere(), stream);
    }

    public void EndHere(Http3Stream stream, Exception? error)
    {
        bool isOver = true;
        try
        {
            isOver = stream.End(error);
        }
        catch (Exception e)
        {
            Break(e);
        }

        if (isOver && !stream.IsWatched)
            IsOver(stream); // as most are, in one turn
        else
            _ = EndAsync(stream, isOver, error);
    }

    private async Task EndAsync(Http3Stream stream, bool isOver, Exception? error)
    {
        var claim = new Claim(stream.Turns);
        try
        {
            if (!isOver)
                await stream.EndAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Break(e);
        }

        if (stream.IsWatched)
        {
            await Lane.OutAsync();
            _watch.Observer.End(stream, error);
            stream.EndTurn(); // for who was told
        }

        using (await Lane.EnterAsync(claim))
            IsOver(stream);
    }

    /// <summary>Nobody has anything to do with the request any more. Its object serves the next one, unless somebody may still come back to it.</summary>
    private void IsOver(Http3Stream stream)
    {
        _streams.Remove(stream.Id);
        _costs -= stream.Cost;
        stream.Release();
        Counts();
        if (!stream.IsLost && _spare.Count < MostSpare)
            _spare.Push(stream);
    }

    private ValueTask Serve(Http3Stream stream)
    {
        if (stream.IsHeadTooLarge)
            stream.Respond(431);
        else if (stream.IsTargetTooLong)
            stream.Respond(414);
        else
            return _watch.Serve(_router, stream);
        return default;
    }

    /// <summary>
    /// A response is written whole, whether its client takes it or not: one that asked for the largest again and again, and took none, would have the
    /// server hold as many as it has streams.
    /// </summary>
    private bool IsFull => Volatile.Read(ref _held) > MostHeld;

    /// <summary>The client is to take some of what it asked before: its requests that wait are served then, one after the other.</summary>
    private async ValueTask ServeLaterAsync(Http3Stream stream)
    {
        Task? room = null;
        using (await Lane.EnterAsync(new Claim(stream.Turns)))
        {
            if (!_isOver && IsFull)
            {
                var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _parked.Enqueue(parked);
                room = parked.Task;
            }
        }

        if (room is not null)
            await room.ConfigureAwait(false);
        await Lane.OutAsync();
        if (stream.IsAborted)
            return; // the connection ended meanwhile
        ValueTask served;
        try
        {
            served = Serve(stream);
        }
        finally
        {
            Lane.Do(static c => c.LetIn(), this); // it may have written its response, and another may do so too when there is still room
        }

        await served.ConfigureAwait(false);
    }

    private void LetIn()
    {
        if (!IsFull && _parked.TryDequeue(out TaskCompletionSource? parked))
            parked.TrySetResult();
    }

    /// <summary>For a stream: so many more bytes are to wait in memory of the connection, of its response or of the body of its request. False: there is no room for them.</summary>
    public bool TryHold(long bytes) => TryAdd(ref _held, bytes);

    private bool TryAdd(ref long what, long bytes)
    {
        what += bytes;
        if (Total <= HeldShare.Own || Counts())
            return true;
        what -= bytes;
        Counts();
        return false;
    }

    private long Total => _held + _costs;

    /// <summary>The same for a few, which wait whether there is room or not.</summary>
    public void Holds(long bytes) => _held += bytes;

    /// <summary>So many bytes wait no longer.</summary>
    public void HoldsNoMore(long bytes)
    {
        _held -= bytes;
        if (Total + bytes > HeldShare.Own)
            Counts();
        if (_held <= MostHeld && _held + bytes > MostHeld)
            LetIn();
    }

    private HeldShare _share;

    /// <summary>What there is now, whoever added to it last.</summary>
    private bool Counts() => _share.TryHold(Total);

    // ---- The other streams of the client --------------------------------------------------------------------

    private const int Control = 0, Push = 1, Encoder = 2, Decoder = 3;

    /// <summary>A stream that is no request: its first bytes say what it is (RFC 9114, 6.2).</summary>
    private async Task FollowAsync(IQuicStream stream)
    {
        var came = new PooledBuffer();
        bool isCritical = false;
        try
        {
            long type = await NumberAsync(stream, came).ConfigureAwait(false);
            if (type is Control or Encoder or Decoder)
            {
                using (await Lane.EnterAsync(Claim.OfConnection))
                {
                    if ((_known & (1 << (int)type)) != 0)
                        throw new Http3Exception(Http3Error.StreamCreation, "The client has two streams of which it may have one.");
                    _known |= 1 << (int)type;
                }

                isCritical = true;
                await (type switch
                {
                    Control => FollowControlAsync(stream, came),
                    Encoder => FollowEncoderAsync(stream, came),
                    _ => FollowDecoderAsync(stream, came),
                }).ConfigureAwait(false);
                throw new Http3Exception(Http3Error.ClosedCriticalStream, "The client ended a stream that the connection needs.");
            }

            if (type == Push)
                throw new Http3Exception(Http3Error.StreamCreation, "A client does not push.");
            if (type >= 0)
            {
                using (await Lane.EnterAsync(Claim.OfConnection))
                    stream.AbortRead((long)Http3Error.StreamCreation); // one that is not known is ignored
            }
        }
        catch (Http3Exception e)
        {
            Fail(e.Error);
        }
        catch (Exception e) when (HttpEngine.IsEnd(e))
        {
            if (isCritical)
                Fail(Http3Error.ClosedCriticalStream);
        }
        catch (Exception e)
        {
            Break(e);
        }
        finally
        {
            came.Release();
            await EndAsync(stream).ConfigureAwait(false);
        }
    }

    private static async ValueTask<bool> PullAsync(IQuicStream stream, PooledBuffer came)
    {
        ReadOnlyMemory<byte> piece = await stream.ReadAsync().ConfigureAwait(false);
        came.Write(piece.Span);
        return piece.Length > 0;
    }

    /// <summary>The next integer, or -1: the stream has ended before it.</summary>
    private static async ValueTask<long> NumberAsync(IQuicStream stream, PooledBuffer came)
    {
        while (true)
        {
            if (Varint.TryRead(came.Written, out long value, out int size))
            {
                came.Consume(size);
                return value;
            }

            if (!await PullAsync(stream, came).ConfigureAwait(false))
                return -1;
        }
    }

    /// <summary>What the client says of the connection (RFC 9114, 6.2.1): its settings, first and once.</summary>
    private async Task FollowControlAsync(IQuicStream stream, PooledBuffer came)
    {
        bool hasSettings = false;
        long mostPush = -1, leaves = long.MaxValue;
        while (true)
        {
            long type = await NumberAsync(stream, came).ConfigureAwait(false);
            if (type < 0)
                return;
            if (hasSettings ? type is Http3Frame.Data or Http3Frame.Headers or Http3Frame.Settings or Http3Frame.PushPromise or 2 or 6 or 8 or 9 : type != Http3Frame.Settings)
                throw new Http3Exception(hasSettings ? Http3Error.FrameUnexpected : Http3Error.MissingSettings, "A frame is not in its place.");
            Noise(1);
            long length = await NumberAsync(stream, came).ConfigureAwait(false);
            if (!Http3Frame.IsKnown(type))
            {
                if (!await SkipAsync(stream, came, length).ConfigureAwait(false))
                    return;
                continue;
            }

            if (length > MostPayload)
                throw new Http3Exception(Http3Error.ExcessiveLoad, "A frame is too large.");
            while (came.Length < length)
            {
                if (!await PullAsync(stream, came).ConfigureAwait(false))
                    return;
            }

            ReadOnlySpan<byte> payload = came.Written[..(int)length];
            if (type == Http3Frame.Settings)
            {
                TakeSettings(payload);
                hasSettings = true;
            }
            else
            {
                if (!Varint.TryRead(payload, out long id, out int size) || size != payload.Length)
                    throw new Http3Exception(Http3Error.Frame, "A frame is not of its size.");
                bool isWrong = type switch
                {
                    Http3Frame.MaxPushId => id < mostPush,
                    Http3Frame.GoAway => id > leaves,
                    _ => true, // there is no push to cancel
                };
                if (isWrong)
                    throw new Http3Exception(Http3Error.Id, "A number is not one that may come now.");
                if (type == Http3Frame.MaxPushId)
                    mostPush = id;
                else
                    leaves = id; // what runs is answered; the client ends the connection
            }

            came.Consume((int)length);
        }
    }

    private static async ValueTask<bool> SkipAsync(IQuicStream stream, PooledBuffer came, long length)
    {
        while (true)
        {
            int here = (int)Math.Min(length, came.Length);
            came.Consume(here);
            if ((length -= here) <= 0)
                return true;
            if (!await PullAsync(stream, came).ConfigureAwait(false))
                return false;
        }
    }

    private static void TakeSettings(ReadOnlySpan<byte> payload)
    {
        ulong seen = 0;
        HashSet<long>? others = null; // that this does not know: few clients have more than one or two
        while (!payload.IsEmpty)
        {
            if (!Varint.TryRead(payload, out long id, out int first) || !Varint.TryRead(payload[first..], out long value, out int second))
                throw new Http3Exception(Http3Error.Frame, "The settings are cut.");
            payload = payload[(first + second)..];
            // Those of HTTP/2 have no place here, and none is told twice. The rest is for the server to know, which sends little enough
            bool isTwice = id < 64 ? (seen & (1UL << (int)id)) != 0 : !(others ??= []).Add(id);
            if (id is 0 or (>= 2 and <= 5) || (id == 8 && value > 1) || isTwice)
                throw new Http3Exception(Http3Error.Settings, "A setting is not valid.");
            if (id < 64)
                seen |= 1UL << (int)id;
        }
    }

    /// <summary>The fields that the client adds to its table, which has no room: it may only say so (RFC 9204, 4.3).</summary>
    private async Task FollowEncoderAsync(IQuicStream stream, PooledBuffer came)
    {
        const int NoRoom = 0x20, More = 0x3F, MostBytes = 10;
        int size = 0; // the bytes of one that goes on: it is not judged before its end, for the stream may end there, which is another error
        do
        {
            foreach (byte b in came.Written)
            {
                bool goesOn = size == 0 ? b == More : (b & 0x80) != 0;
                if ((goesOn && ++size <= MostBytes) || (size == 0 && b == NoRoom))
                    continue;
                throw new Http3Exception(Http3Error.QpackEncoderStream, "A field is added to a table that has no room.");
            }

            Noise(came.Length);
            came.Release();
        }
        while (await PullAsync(stream, came).ConfigureAwait(false));
    }

    /// <summary>What the client says of the fields that the server added to its table: that it reads a stream no more, and nothing else, for there are none.</summary>
    private async Task FollowDecoderAsync(IQuicStream stream, PooledBuffer came)
    {
        const int Cancelled = 0x40, Kind = 0xC0, Mask = 0x3F;
        bool isLong = false; // the number of the stream goes on
        do
        {
            foreach (byte b in came.Written)
            {
                if (isLong)
                    isLong = (b & 0x80) != 0;
                else if ((b & Kind) == Cancelled)
                    isLong = (b & Mask) == Mask;
                else
                    throw new Http3Exception(Http3Error.QpackDecoderStream, "The client acknowledges what it was not told.");
            }

            Noise(came.Length);
            came.Release();
        }
        while (await PullAsync(stream, came).ConfigureAwait(false));
    }
}
