using System.Buffers;
using System.Runtime.CompilerServices;
using Evariops.Http.Buffers;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;

namespace Evariops.Http.Quic;

/// <summary>
/// A stream of a connection (RFC 9000, 2 to 4): what the client sends of it is put in order and waits to be read, and what the server writes leaves and stays until the
/// client has it. Whoever serves the stream calls <see cref="IQuicStream"/>; the rest is the connection's, which holds its lock meanwhile.
/// </summary>
/// <param name="link">The connection.</param>
internal sealed class QuicStream(QuicLink link) : IQuicStream
{
    /// <summary>What is of one stream: made anew by <see cref="Begin"/>, for the object serves one after the other.</summary>
    private struct Turn
    {
        public long Id;

        // What comes
        public int Window;
        public long Came;               // up to where, holes included
        public long Allowed;            // what the client was told that it may send
        public long FinalSize;          // once it is known
        public bool IsReadOver;         // nothing of it is wanted any more, or comes
        public IOException? ReadError;
        public volatile bool IsEnded;
        public long StopError;          // to be told
        public bool TellsRoom;
        public byte[]? Given;           // what the reader has lies in this array of the pool, and counts as if it were not read
        public int GivenLength;

        // What leaves
        public bool Sends;
        public long MaySend;
        public bool Ends, HasSentEnd, HasEndArrived;
        public bool IsReset, TellsReset, HasResetArrived;
        public long ResetError;
        public IOException? WriteError;
        public long GoesOnAt;           // once the client has all up to there, whoever waits writes on

        public bool IsDisposed;
        public bool IsLeft, IsForgotten; // by whoever served it, and by the connection: once it is both, it may be another
        public Departure Departure;
    }

    private Turn _turn;
    private uint _number; // of the turn: a packet may tell of one that is over, when what it held was told by another too

    private readonly Incoming _in = new();
    private readonly Outgoing _out = new();
    private readonly Signal _readable = new(goesOnElsewhere: true), _written = new(goesOnElsewhere: true);

    /// <param name="id">Which of its streams this is from now on.</param>
    /// <param name="window">The bytes that the client may send before they are read, or 0: it sends none.</param>
    /// <param name="allowed">Those that it takes for now, or -1: the server sends none.</param>
    public QuicStream Begin(long id, int window, long allowed)
    {
        _turn = default;
        _number++;
        _turn.Id = id;
        _turn.Allowed = _turn.Window = window;
        _turn.FinalSize = _turn.StopError = -1;
        _turn.MaySend = allowed;
        _turn.Sends = allowed >= 0;
        _in.Begin();
        _out.Begin();
        return this;
    }

    public CancellationToken ClientLeft => _turn.Departure.Token;

    public long Id => _turn.Id;

    public bool IsBidirectional => (_turn.Id & 2) == 0;

    public bool IsEnded => _turn.IsEnded;

    /// <summary>Whether the connection has it among those that have something to send: it may be there still when it is another.</summary>
    public bool IsQueued { get; set; }

    /// <summary>What a packet tells of it.</summary>
    private Sent Of(Told what, long start = 0, long end = 0, bool isLast = false) => new(what, this, start, end, isLast, _number);

    private static IOException GivenUp(string by) => new($"The {by} gave the stream up.");

    // ---- For who serves it --------------------------------------------------------------------------------------

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync()
    {
        while (true)
        {
            ValueTask more;
            bool tells;
            ReadOnlyMemory<byte> piece;
            lock (link.Hold)
            {
                tells = TakeBack();
                if (_turn.ReadError is not null)
                    throw new IOException(_turn.ReadError.Message, _turn.ReadError);
                piece = _in.Take(out _turn.Given);
                _turn.GivenLength = piece.Length;
                _turn.IsEnded = _in.Read == _turn.FinalSize;
                more = _turn.GivenLength > 0 || _turn.IsEnded ? default : _readable.Wait();
                if (_turn.IsEnded)
                    link.Settle(this);
            }

            if (tells)
                link.Wake();
            if (piece.Length > 0 || _turn.IsEnded)
                return piece;
            await more.ConfigureAwait(false);
        }
    }

    /// <summary>The reader is done with what it had, and the client may send as much again. Gives whether it is to be told.</summary>
    private bool TakeBack()
    {
        Unsent.GiveBack(_turn.Given);
        int count = _turn.GivenLength;
        (_turn.Given, _turn.GivenLength) = (null, 0);
        return count > 0 && !_turn.IsReadOver && link.Consume(count) | GiveRoom();
    }

    /// <summary>Lets the client go on once it has used half of what it may: a word for each byte would be more words than bytes.</summary>
    private bool GiveRoom()
    {
        long used = _in.Read - _turn.GivenLength;
        if (_turn.FinalSize >= 0 || used + _turn.Window - _turn.Allowed < _turn.Window / 2)
            return false;
        _turn.Allowed = used + _turn.Window;
        _turn.TellsRoom = true;
        link.Queue(this);
        return true;
    }

    private const int MostAhead = 512 * 1024; // of what the client has not, before the next is waited for
    private const int WorthKeeping = 1024;    // of what lies in an array: that of a smaller piece would be empty for the most part, for as long as the client has not said that it came

    public ValueTask WriteAsync(in QuicPiece piece)
    {
        (ReadOnlyMemory<byte> bytes, byte[]? array, bool isLast, bool isFollowed) = piece;
        ValueTask room = default;
        lock (link.Hold)
        {
            if (_turn.WriteError is not null || _turn.Ends)
            {
                if (array is not null)
                    ArrayPool<byte>.Shared.Return(array);
                throw _turn.WriteError is null ? new InvalidOperationException("The stream has ended.") : new IOException(_turn.WriteError.Message, _turn.WriteError);
            }

            if (bytes.Length <= WorthKeeping && link.TryKeep(Outgoing.CostOf(bytes.Length)))
            {
                _out.Write(bytes.Span);
                if (array is not null)
                    ArrayPool<byte>.Shared.Return(array);
            }
            else
            {
                bool isCounted = array is not null && link.TryKeep(array.Length);
                _out.Add(bytes, array, isCounted ? array!.Length : 0);
                if (array is null ? _out.Written - _out.Acknowledged > MostAhead : !isCounted) // there is no more memory for it: its writer, which counts it too, waits until the client has all
                {
                    _turn.GoesOnAt = array is null ? _out.Written - MostAhead / 2 : _out.Written;
                    room = _written.Wait();
                    isFollowed = false;
                }
            }

            _turn.Ends = isLast;
            link.Queue(this);
        }

        if (!isFollowed)
            link.Wake();
        return room;
    }

    public void AbortRead(long error)
    {
        lock (link.Hold)
        {
            if (_turn.IsReadOver || _turn.IsEnded)
                return;
            if (_turn.FinalSize < 0)
                _turn.StopError = error; // else, all of it is known, if not there
            EndRead(GivenUp("server"));
            link.Queue(this);
            link.Settle(this);
        }

        link.Wake();
    }

    public void AbortWrite(long error)
    {
        lock (link.Hold)
            Reset(error, GivenUp("server"));
        link.Wake();
    }

    /// <summary>Nobody serves it any more. What was written still leaves; what was not ended by then never will be, and the client has to see it.</summary>
    public ValueTask DisposeAsync()
    {
        lock (link.Hold)
        {
            _turn.IsDisposed = true;
            TakeBack();
            if (!_turn.Ends)
                Reset((long)Http3Error.RequestCancelled, GivenUp("server"));
            if (_turn.Window > 0 && !_turn.IsEnded && !_turn.IsReadOver)
            {
                if (_turn.FinalSize < 0)
                    _turn.StopError = (long)Http3Error.RequestCancelled;
                EndRead(GivenUp("server"));
                link.Queue(this);
            }

            link.Settle(this);
        }

        link.Wake();
        return default;
    }

    public void Leave()
    {
        lock (link.Hold)
        {
            _turn.IsLeft = true;
            if (_turn.IsForgotten)
                link.Keep(this);
        }
    }

    /// <summary>The connection knows nothing of it any more. Gives whether nobody else does either.</summary>
    public bool Forget()
    {
        _turn.IsForgotten = true;
        return _turn.IsLeft;
    }

    // ---- What the client does ------------------------------------------------------------------------------------

    /// <summary>Whether both ends have said all that they had to, the client has all that it was sent, and nobody serves it: it may be forgotten.</summary>
    public bool IsOver => _turn.IsDisposed && (_turn.Window == 0 || (_turn.FinalSize >= 0 && (_turn.IsReadOver || _turn.IsEnded))) && (!_turn.Sends || _turn.HasResetArrived || (_turn.HasEndArrived && _out.Acknowledged == _out.Written));

    public void Take(long offset, ReadOnlySpan<byte> bytes, bool isLast)
    {
        long end = offset + bytes.Length;
        See(end, isLast);
        if (_turn.IsReadOver)
        {
            link.Settle(this);
            return;
        }

        if (!link.MayKeep)
        {
            if (_turn.FinalSize < 0)
                _turn.StopError = (long)Http3Error.ExcessiveLoad;
            EndRead(new IOException("There is no memory left for what the client sends."));
            link.Queue(this);
            link.Settle(this);
            return;
        }

        _in.Write(offset, bytes);
        if (_in.Ready > _in.Read || _in.Ready == _turn.FinalSize)
            link.Raise(_readable);
    }

    /// <summary>The client has sent up to there, and may be no more: it has to hold to what it was told, and to what it said itself.</summary>
    private void See(long end, bool isLast)
    {
        if (end >= 1L << 62)
            throw new QuicException(QuicError.FrameEncoding, "A stream is longer than any may be.");
        if ((_turn.FinalSize >= 0 && end > _turn.FinalSize) || (isLast && end < _turn.Came)) // which is its final size, once that is known
            throw new QuicException(QuicError.FinalSize, "A stream has two ends.");
        if (end > _turn.Allowed)
            throw new QuicException(QuicError.FlowControl, "The client sends more on a stream than it may.");
        if (end > _turn.Came)
        {
            link.Count(end - _turn.Came);
            if (_turn.IsReadOver)
                link.Consume(end - _turn.Came); // nobody will
            _turn.Came = end;
        }

        if (isLast)
            _turn.FinalSize = end;
    }

    /// <summary>Whether it is worth keeping for another: one that had much to remember has the memory for that, which nobody counts.</summary>
    public bool IsLight => !_in.WasLong && !_out.WasLong;

    /// <summary>
    /// The client gives up what it sends. All of it may be there, when it had said already where that ends (RFC 9000, 3.2): then nothing changes. Otherwise it is not whole, though every byte has come that was sent, and who
    /// reads it is not to take it for that.
    /// </summary>
    public void TakeReset(long finalSize)
    {
        bool isWhole = _in.Ready == _turn.FinalSize;
        See(finalSize, isLast: true);
        if (!_turn.IsReadOver && !isWhole)
        {
            EndRead(GivenUp("client"));
            _turn.Departure.Tell(); // its request will never be whole
        }

        link.Settle(this);
    }

    /// <summary>Nothing more is read. What came counts as if it had been: the client has its room back for other streams.</summary>
    private void EndRead(IOException error)
    {
        link.Consume(_turn.Came - _in.Read + _turn.GivenLength);
        _turn.IsReadOver = true;
        _turn.TellsRoom = false;
        _turn.ReadError = error;
        _in.Release();
        link.Raise(_readable);
    }

    /// <summary>The client reads no more: what it was sent is of no use, and it is told where that ends.</summary>
    public void TakeStop(long error) => Reset(error, GivenUp("client"));

    private void Reset(long error, IOException reason)
    {
        if (_turn.IsReset || !_turn.Sends || (_turn.HasEndArrived && _out.Acknowledged == _out.Written))
            return;
        (_turn.IsReset, _turn.TellsReset, _turn.ResetError, _turn.WriteError) = (true, true, error, reason);
        _turn.Departure.Tell();
        ReleaseOut();
        link.Queue(this);
    }

    private void ReleaseOut()
    {
        int cost = _out.Cost;
        _out.Release();
        link.KeepsNoMore(cost);
        _written.Fail(this, static s => s._turn.WriteError);
    }

    public void Allow(long most)
    {
        if (most <= _turn.MaySend)
            return;
        _turn.MaySend = most;
        link.Queue(this);
    }

    /// <summary>The connection is over, for a reason.</summary>
    public void Cut(IOException reason)
    {
        _turn.ReadError ??= reason;
        _turn.WriteError ??= reason;
        _turn.IsReadOver = _turn.IsReset = true;
        _turn.Departure.Tell();
        _in.Release();
        ReleaseOut();
        link.Raise(_readable);
    }

    // ---- What it sends ---------------------------------------------------------------------------------------------

    /// <summary>Whether something would leave now.</summary>
    public bool HasToSend => _turn.StopError >= 0 || _turn.TellsRoom || _turn.TellsReset || HasData;

    private bool HasData => !_turn.IsReset && _turn.Sends && (_out.HasToSend(Math.Min(_turn.MaySend, _out.Sent + link.MaySend)) || (_turn.Ends && !_turn.HasSentEnd && _out.Sent == _out.Written));

    /// <summary>Writes what there is room for, and what of that is to be told again if it is lost.</summary>
    public void Write(ref FrameWriter writer, Recovery sent)
    {
        if (_turn.StopError >= 0 && writer.Left >= FrameWriter.MostOf(2))
        {
            writer.Byte(FrameType.StopSending);
            writer.Number(_turn.Id);
            writer.Number(_turn.StopError);
            sent.Add(QuicLink.Application, Of(Told.StreamStop, _turn.StopError));
            _turn.StopError = -1;
        }

        if (_turn.TellsRoom && writer.Left >= FrameWriter.MostOf(2))
        {
            writer.Byte(FrameType.MaxStreamData);
            writer.Number(_turn.Id);
            writer.Number(_turn.Allowed);
            sent.Add(QuicLink.Application, Of(Told.StreamRoom, _turn.Allowed));
            _turn.TellsRoom = false;
        }

        if (_turn.TellsReset && writer.Left >= FrameWriter.MostOf(3))
        {
            writer.Byte(FrameType.ResetStream);
            writer.Number(_turn.Id);
            writer.Number(_turn.ResetError);
            writer.Number(_out.Sent);
            sent.Add(QuicLink.Application, Of(Told.StreamReset));
            _turn.TellsReset = false;
        }

        while (HasData && WriteData(ref writer, sent))
        {
        }
    }

    private bool WriteData(ref FrameWriter writer, Recovery sent)
    {
        const int LengthSize = 2, LeastData = 16;
        int header = 1 + FrameWriter.SizeOf(_turn.Id) + FrameWriter.SizeOf(_out.Written) + LengthSize;
        if (writer.Left < header + LeastData)
            return false;
        long before = _out.Sent;
        (long offset, int length) = _out.Next(writer.Left - header, Math.Min(_turn.MaySend, before + link.MaySend));
        link.Spend(_out.Sent - before);
        bool isLast = _turn.Ends && offset + length == _out.Written;
        _turn.HasSentEnd |= isLast;
        writer.Byte((byte)(FrameType.Stream | FrameType.StreamHasOffset | FrameType.StreamHasLength | (isLast ? FrameType.StreamEnds : 0)));
        writer.Number(_turn.Id);
        writer.Number(offset);
        writer.Short(length);
        _out.WriteTo(ref writer, offset, length);
        sent.Add(QuicLink.Application, Of(Told.StreamData, offset, offset + length, isLast));
        return true;
    }

    /// <summary>The client has this.</summary>
    public void Acknowledge(in Sent told)
    {
        if (told.Turn != _number)
            return;
        switch (told.What)
        {
            case Told.StreamData when !_turn.IsReset:
                int cost = _out.Cost;
                _out.Acknowledge(told.Start, told.End);
                link.KeepsNoMore(cost - _out.Cost);
                if (_out.Acknowledged >= _turn.GoesOnAt)
                    link.Raise(_written);
                _turn.HasEndArrived |= told.IsLast;
                _turn.HasSentEnd |= told.IsLast; // though it was taken for lost
                break;
            case Told.StreamReset:
                _turn.HasResetArrived = true;
                break;
        }

        link.Settle(this);
    }

    /// <summary>This did not come: it is told again, unless something else has made it useless.</summary>
    public void Lose(in Sent told)
    {
        if (told.Turn != _number)
            return;
        switch (told.What)
        {
            case Told.StreamData when !_turn.IsReset:
                _out.Lose(told.Start, told.End);
                if (told.IsLast && !_turn.HasEndArrived)
                    _turn.HasSentEnd = false;
                break;
            case Told.StreamReset:
                _turn.TellsReset = !_turn.HasResetArrived;
                break;
            case Told.StreamStop when _turn.FinalSize < 0:
                _turn.StopError = told.Start;
                break;
            case Told.StreamRoom when told.Start == _turn.Allowed && _turn.FinalSize < 0 && !_turn.IsReadOver:
                _turn.TellsRoom = true;
                break;
        }

        if (HasToSend)
            link.Queue(this);
    }
}
