using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Protocol;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Http2;

/// <summary>A request of HTTP/2 and its response. Everything here is done by whoever holds the connection (<see cref="Http2Connection.Enter"/>).</summary>
internal sealed class Http2Stream(Http2Connection connection) : StreamExchange
{
    private const int MostWaiting = 64 * 1024; // of what is written before its writer waits
    private const int Ahead = 8;               // times what came of a body that is read whole is what it has room for

    /// <summary>What is of one request, beside what each version has of them: made anew by <see cref="Begin"/>.</summary>
    private struct Turn
    {
        public int Id;
        public long SendWindow, ReceiveWindow;
        public int Credit;             // received and read, not told to the client yet
        public int Uncredited;         // received, and not read
        public bool IsAborted, IsQueued, IsKept, IsServed;
        public int Counted;            // of what it costs, by its connection
        public int Lingered, Silent;   // seconds

        // The request
        public long BodyReceived, Before, Given;
        public long Ahead;             // of the room for it, that nothing has come for yet
        public bool WantsWhole, HasTold;
        public int Most;
        public int Waited, Stuck;      // seconds, for the body and for room

        // The response
        public bool HasStarted, HasEnded;
        public long ToWrite;
    }

    private Turn _turn;

    // Memory that serves again, and is empty between two requests
    private PooledBuffer _receiving = new(), _reading = new();
    private PooledBuffer? _fields, _trailers;
    private readonly Unsent _rest = new();
    private readonly Signal _readable = new(), _writable = new();

    public int Id => _turn.Id;
    public ref long SendWindow => ref _turn.SendWindow;
    public ref long ReceiveWindow => ref _turn.ReceiveWindow;
    public ref int Credit => ref _turn.Credit;
    public ref int Uncredited => ref _turn.Uncredited;
    public ref bool IsQueued => ref _turn.IsQueued;
    public ref bool IsKept => ref _turn.IsKept;
    public ref bool IsServed => ref _turn.IsServed;
    public ref int Counted => ref _turn.Counted;
    public bool IsAborted => _turn.IsAborted;

    /// <summary>The seconds since all of its response left, while its client has not ended its side.</summary>
    public ref int Lingered => ref _turn.Lingered;

    /// <summary>What it takes of memory by itself, its head included.</summary>
    public int Cost => 2 * 1024 + Head.Bytes.Length;

    internal override bool HasStarted => _turn.HasStarted;

    internal override long? ContentLength => Length >= 0 ? Length : RemoteEnded && _turn.BodyReceived == 0 ? 0 : null;

    /// <summary>Whether all that the response is made of has left: the stream is over.</summary>
    public bool IsSent => _turn.HasEnded && Waiting == 0;

    /// <summary>Whether more of its body came than is read for nothing.</summary>
    public bool IsBodyLarge => _turn.BodyReceived > 256 * 1024;

    internal override ConnectionWatch Watch => connection.Watch;

    internal override Version Version => HttpVersion.Version20;

    /// <summary>For the rest of its body. A WebSocket may say nothing for as long as it likes.</summary>
    public bool WaitsForBody => _readable.IsAwaited && !IsSocket;

    /// <summary>
    /// Asked once a second: whether its client is too slow, whatever it does on other streams. A body whose length was told, or that is read whole, comes at some speed, as over HTTP/1.1; one that is streamed
    /// may be silent for as long as the connection is let. A response may wait for room as long too, but not in the last of the memory.
    /// </summary>
    public bool IsLate()
    {
        if (_readable.IsAwaited && (IsSocket ? IsInsideMessage : _turn.WantsWhole || Length >= 0) && (Patience.IsBodyLate(++_turn.Waited, _turn.BodyReceived - _turn.Before) || Patience.IsStuck(++_turn.Silent)))
            return true;
        _turn.Stuck = Waiting > 0 && SendWindow <= 0 ? _turn.Stuck + 1 : 0;
        return HeldBytes.IsShort && Patience.IsStuck(_turn.Stuck);
    }

    /// <summary>
    /// Asked once a second too: whether a WebSocket has lost its client. One that is silent for long, and has all that it was sent, is asked whether it is there by a ping that nobody else knows of: whoever
    /// serves it waits for a message meanwhile, and writes nothing.
    /// </summary>
    public bool HasVanished()
    {
        if (!IsSocket || !_readable.IsAwaited || IsInsideMessage || Waiting > 0)
            return false;
        if (IsToBeAsked(++_turn.Silent) && connection.TryHold(WebSocketLink.PingFrame.Length))
        {
            _rest.Write(WebSocketLink.PingFrame);
            connection.Queue(this);
        }

        return IsGone(_turn.Silent);
    }

    /// <summary>The message counts from here on, and not what came before it.</summary>
    public override void WaitsForRestOfMessage(bool isWaited)
    {
        base.WaitsForRestOfMessage(isWaited);
        _turn.Waited = 0;
        _turn.Before = _turn.BodyReceived;
    }

    public long Waiting => _rest.Length;

    private protected override Head RentHead() => connection.RentHead();

    private protected override void ReturnHead(Head head) => connection.ReturnHead(head);

    /// <summary>A request begins. The one before is over for its handler already, if it had one (<see cref="EndTurn"/>).</summary>
    public void Begin(int id, long sendWindow, int receiveWindow, bool isEnded)
    {
        BeginHead(isEnded);
        _turn = default;
        _turn.Id = id;
        (_turn.SendWindow, _turn.ReceiveWindow) = (sendWindow, receiveWindow);
        _turn.ToWrite = -1;
    }

    private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _served;
    private Action? _isDone;

    /// <summary>Its handler waits: the connection is told once it is done. By what the stream has already, for each that waits would make an object otherwise.</summary>
    public void Follow(ValueTask served)
    {
        _served = served.ConfigureAwait(false).GetAwaiter();
        if (_served.IsCompleted)
            IsDone(); // it has failed
        else
            _served.OnCompleted(_isDone ??= IsDone); // in the context of the connection, and not in that of the handler: others are served there
    }

    private void IsDone()
    {
        ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter served = _served;
        _served = default; // the stream may serve another before this returns
        Exception? error = null;
        try
        {
            served.GetResult();
        }
        catch (Exception e)
        {
            error = e;
        }

        connection.HandlerIsDone(this, error);
    }

    public void Release()
    {
        ReleaseHead();
        connection.KeepsNoMore(_receiving.Length + _reading.Length + _turn.Ahead);
        _turn.Ahead = 0;
        _receiving.Release();
        _reading.Release();
        GiveUpRest();
        _fields?.Release();
        _trailers?.Release();
    }

    // ---- The body of the request ----------------------------------------------------------------------------

    /// <summary>Bytes of the body, or its end. False: they are not those that were told. Whoever waits goes on, and the stream may be over after this.</summary>
    public bool Receive(ReadOnlySpan<byte> data, bool isLast)
    {
        _turn.BodyReceived += data.Length;
        _turn.Silent = 0;
        if (Length >= 0 && (_turn.BodyReceived > Length || (isLast && _turn.BodyReceived != Length)))
            return false;
        if (IsServed)
        {
            connection.Read(this, data.Length); // nobody reads it any more
            RemoteEnded |= isLast;
            return true;
        }

        if (!data.IsEmpty)
        {
            if (_turn.WantsWhole && Length > 0)
                MakeRoom(data.Length);
            _receiving.Write(data);
            if (_turn.WantsWhole)
                connection.Read(this, data.Length); // the client is not to wait for the end before it sends it
        }

        RemoteEnded |= isLast;
        if (isLast || !_turn.WantsWhole || _receiving.Length > _turn.Most)
            _readable.Set();
        return true;
    }

    /// <summary>
    /// Room for so many bytes more of a body that is read whole, and for some of those that it is told to have: a few times what came, so that what is there is not copied each time that there is more. That counts as if it
    /// had come.
    /// </summary>
    private void MakeRoom(int more)
    {
        long known = Math.Min(_turn.Ahead, more);
        connection.KeepsNoMore(known); // it has come, and counts for that
        _turn.Ahead -= known;
        if (_receiving.Free >= more)
            return;
        long come = _receiving.Length + more, ahead = Math.Min(Length, Ahead * come) - come;
        if (ahead <= 0 || !connection.TryKeep(ahead))
            return;
        _turn.Ahead += ahead;
        _receiving.GetSpan((int)(more + ahead));
    }

    internal override ValueTask<ReadOnlyMemory<byte>> ReadWholeAsync(int most)
    {
        if (Length > most)
            RequestException.ThrowTooLarge(most);
        if (!RemoteEnded || _receiving.Length > 0)
            return ReadWhole(most);
        CheckTrailers();
        return default;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadOnlyMemory<byte>> ReadWhole(int most)
    {
        ValueTask waiting = default;
        bool taken = connection.Enter();
        try
        {
            _turn.WantsWhole = true;
            _turn.Most = most;
            connection.Read(this, Uncredited);
            if (!RemoteEnded && _receiving.Length <= most)
                waiting = WaitForBody();
        }
        finally
        {
            connection.Exit(taken);
        }

        await waiting.ConfigureAwait(false);
        if (_receiving.Length > most)
            RequestException.ThrowTooLarge(most);
        CheckTrailers();
        return _receiving.WrittenMemory;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal override async ValueTask<ReadOnlyMemory<byte>> ReadAsync()
    {
        while (true)
        {
            ValueTask waiting;
            bool taken = connection.Enter();
            try
            {
                connection.KeepsNoMore(_reading.Length);
                _reading.Clear();
                (_reading, _receiving) = (_receiving, _reading);
                if (_reading.Length > 0)
                {
                    connection.Read(this, _reading.Length);
                    if (!IsSocket && Math.Max(Length, _turn.Given += _reading.Length) > MostOfBody)
                        RequestException.ThrowTooLarge(MostOfBody);
                    return _reading.WrittenMemory;
                }

                if (RemoteEnded || IsToldToStop)
                {
                    CheckTrailers();
                    return default;
                }

                waiting = WaitForBody();
            }
            finally
            {
                connection.Exit(taken);
            }

            await waiting.ConfigureAwait(false);
        }
    }

    private protected override void WakeReader() => _readable.Set();

    private protected override Exception TooMuch() => new Http2Exception(Http2Error.EnhanceYourCalm, "The headers are too large.");

    /// <summary>The body is waited for: a client that asked whether to send it is told to (RFC 9110, 10.1.1).</summary>
    private ValueTask WaitForBody()
    {
        ValueTask waiting = Wait(_readable);
        if (!_turn.HasTold && !_turn.HasStarted && AsksWhetherToSend)
            connection.WriteContinue(Id);
        _turn.HasTold = true;
        return waiting;
    }

    private ValueTask Wait(Signal signal) => IsAborted ? throw Aborted() : signal.Wait();

    private static ClientGoneException Aborted() => new("The stream was reset.");

    internal override void EndTurn()
    {
        base.EndTurn();
        IsLost |= _readable.IsAwaited || _writable.IsAwaited;
        _readable.Fail(this, static _ => Aborted());
        _writable.Fail(this, static _ => Aborted());
    }

    /// <summary>The stream is over before its response: whoever waits for it learns it.</summary>
    public void Abort()
    {
        _turn.IsAborted = true;
        TellLeft();
        GiveUpRest();
        _readable.Fail(this, static _ => Aborted());
        _writable.Fail(this, static _ => Aborted());
    }

    // ---- The response ---------------------------------------------------------------------------------------

    private protected override void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        PooledBuffer fields = _fields ??= new PooledBuffer();
        fields.Advance(HpackEncoder.WriteField(fields.GetSpan(name.Length + value.Length + 16), name, value));
    }

    internal override void WriteTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        PooledBuffer trailers = _trailers ??= new PooledBuffer();
        trailers.Advance(HpackEncoder.WriteField(trailers.GetSpan(name.Length + value.Length + 16), name, value));
    }

    /// <summary>What goes behind the body, coded; empty, its last frame ends the stream.</summary>
    public ReadOnlySpan<byte> Trailers => _trailers is null ? default : _trailers.Written;

    /// <summary>What is written here leaves at once, as far as the client takes it.</summary>
    internal override ValueTask FlushAsync() => default;

    private void WriteHead(ReadOnlySpan<byte> contentType, long length, bool isLast)
    {
        Announce(connection.Watch);
        if (Status is 204 or 304)
            length = -1;
        Log?.Sends(contentType, length);
        connection.WriteHeaders(Id, StatusToTell, contentType, length, _fields is null ? default : _fields.Written, isLast);
        _fields?.Release();
        _turn.HasStarted = true;
        _turn.HasEnded = isLast;
    }

    internal override void Respond(ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
                return;
            Check(connection.IsKnown(contentType) ? default : contentType, !body.IsEmpty, _turn.HasStarted);
            bool hasBody = !body.IsEmpty && Verb != Verb.Head, waits = hasBody && !connection.MayWriteWhole(this, body.Length);
            if (hasBody && !waits && _fields is not { Length: > 0 } && Log is null && connection.Watch.Announces is null)
            {
                connection.WriteShort(this, StatusToTell, contentType, body);
                _turn.HasStarted = _turn.HasEnded = true;
                return;
            }

            if (waits && !connection.TryHold(body.Length))
            {
                Refuse();
                return;
            }

            WriteHead(contentType, body.Length, !hasBody);
            if (!hasBody)
                return;
            _turn.HasEnded = true;
            if (!waits)
            {
                connection.WriteData(this, body, isLast: true);
                return;
            }

            _rest.Write(body);
            connection.Queue(this);
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    internal override int WorthKeeping => Unsent.WorthShowing;

    private protected override void RespondPieces(ReadOnlySpan<byte> contentType, Unsent body)
    {
        int length = checked((int)body.Length);
        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
                return;
            Check(contentType, hasBody: true, _turn.HasStarted);
            if (Verb == Verb.Head)
            {
                WriteHead(contentType, length, isLast: true);
                return;
            }

            if (!connection.TryHold(body.Held))
            {
                Refuse();
                return;
            }

            WriteHead(contentType, length, isLast: false);
            _turn.HasEnded = true;
            bool isWhole = connection.MayWriteWhole(this, length);
            body.MoveTo(_rest);
            while (isWhole && Waiting > 0)
                SendNext(length);
            connection.Queue(this);
        }
        finally
        {
            body.GiveUp();
            connection.Exit(taken);
        }
    }

    /// <summary>The client does not take the response, and there is no memory left for it to wait in.</summary>
    private void Refuse()
    {
        _fields?.Release();
        Status = 503;
        WriteHead(default, 0, isLast: true);
    }

    internal override void Start(ReadOnlySpan<byte> contentType, long length)
    {
        Check(contentType, hasBody: false, _turn.HasStarted);
        if (HasNoBody)
            length = 0;
        bool taken = connection.Enter();
        try
        {
            if (!IsAborted)
                WriteHead(contentType, length, isLast: false);
            _turn.HasStarted = true;
            _turn.ToWrite = length;
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    internal override ValueTask WriteAsync(BodyPiece piece)
    {
        CheckPiece(_turn.HasStarted && !_turn.HasEnded);
        if (piece.Length == 0 || Verb == Verb.Head)
        {
            piece.GiveBack();
            return default;
        }

        bool taken = connection.Enter();
        try
        {
            if (IsAborted)
            {
                piece.GiveBack();
                throw Aborted();
            }

            if (_turn.ToWrite >= 0 && (_turn.ToWrite -= piece.Length) < 0)
                throw new InvalidOperationException("The response is longer than was told.");
            if (!connection.TryHold(piece.Length))
            {
                piece.GiveBack();
                connection.GiveUp(this, Http2Error.EnhanceYourCalm);
                throw Aborted();
            }

            piece.AddTo(_rest);
            connection.Queue(this);
            return _rest.Held < MostWaiting ? default : Wait(_writable);
        }
        finally
        {
            connection.Exit(taken);
        }
    }

    /// <summary>The handler is done.</summary>
    public void End(Exception? error)
    {
        if (IsAborted)
            return;
        if (!_turn.HasStarted)
        {
            if (error is not null)
                _fields?.Release();
            RespondTo(error);
        }
        else if (error is not null || (_turn.ToWrite > 0 && Verb != Verb.Head))
        {
            connection.Reset(this, Http2Error.InternalError); // it is not whole, and the client has to see that
        }
        else if (!_turn.HasEnded)
        {
            _turn.HasEnded = true;
            if (Waiting == 0)
                connection.WriteEnd(this);
        }
    }

    /// <summary>What waits in <see cref="_rest"/> is counted by the connection, with that of all its streams.</summary>
    private void GiveUpRest() => connection.HoldsNoMore(_rest.GiveUp(connection.Leaving));

    /// <summary>Has the next of what waits leave, <paramref name="most"/> bytes at most. Gives whether that is the end of the response. There is something.</summary>
    public bool SendNext(int most)
    {
        ReadOnlyMemory<byte> next = _rest.Next(most, out bool isHeld);
        bool isLast = _turn.HasEnded && next.Length == Waiting, isEnd = isLast && Trailers.IsEmpty;
        bool isShown = connection.ShowData(this, next, isHeld, isEnd);
        _rest.Sent(next.Length, isShown, connection.Leaving);
        if (isHeld)
            connection.HoldsNoMore(next.Length);
        if (isLast && !isEnd)
            connection.WriteEnd(this);
        return isLast;
    }

    /// <summary>The writer that waited for room goes on.</summary>
    public void TellRoom()
    {
        if (_writable.IsAwaited && _rest.Held < MostWaiting / 2)
            _writable.Set();
    }
}
