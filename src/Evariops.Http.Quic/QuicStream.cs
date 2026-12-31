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
/// <param name="id">Which of its streams this is.</param>
/// <param name="window">The bytes that the client may send before they are read, or 0: it sends none.</param>
/// <param name="allowed">Those that it takes for now, or -1: the server sends none.</param>
internal sealed class QuicStream(QuicLink link, long id, int window, long allowed) : IQuicStream
{
    // What comes
    private readonly Incoming _in = new();
    private readonly Signal _readable = new(goesOnElsewhere: true);
    private long _came;               // up to where, holes included
    private long _allowed = window;   // what the client was told that it may send
    private long _finalSize = -1;     // once it is known
    private bool _isReadOver;         // nothing of it is wanted any more, or comes
    private IOException? _readError;
    private volatile bool _isEnded;
    private long _stopError = -1;     // to be told
    private bool _tellsRoom;

    // What leaves
    private readonly Outgoing _out = new();
    private readonly Signal _written = new(goesOnElsewhere: true);
    private readonly bool _sends = allowed >= 0;
    private long _maySend = allowed;
    private bool _ends, _hasSentEnd, _hasEndArrived;
    private bool _isReset, _tellsReset, _hasResetArrived;
    private long _resetError;
    private IOException? _writeError;

    private bool _isDisposed;
    private Departure _departure;

    public CancellationToken ClientLeft => _departure.Token;

    public long Id => id;

    public bool IsBidirectional => (id & 2) == 0;

    public bool IsEnded => _isEnded;

    /// <summary>Whether the connection has it among those that have something to send.</summary>
    public bool IsQueued { get; set; }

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
                if (_readError is not null)
                    throw new IOException(_readError.Message, _readError);
                piece = _in.Take(out _given);
                _givenLength = piece.Length;
                _isEnded = _in.Read == _finalSize;
                more = _givenLength > 0 || _isEnded ? default : _readable.Wait();
                if (_isEnded)
                    link.Settle(this);
            }

            if (tells)
                link.Wake();
            if (piece.Length > 0 || _isEnded)
                return piece;
            await more.ConfigureAwait(false);
        }
    }

    // What the reader has: it lies in this array of the pool, and counts as if it were not read
    private byte[]? _given;
    private int _givenLength;

    /// <summary>The reader is done with what it had, and the client may send as much again. Gives whether it is to be told.</summary>
    private bool TakeBack()
    {
        Unsent.GiveBack(_given);
        int count = _givenLength;
        (_given, _givenLength) = (null, 0);
        return count > 0 && !_isReadOver && link.Consume(count) | GiveRoom();
    }

    /// <summary>Lets the client go on once it has used half of what it may: a word for each byte would be more words than bytes.</summary>
    private bool GiveRoom()
    {
        long used = _in.Read - _givenLength;
        if (_finalSize >= 0 || used + window - _allowed < window / 2)
            return false;
        _allowed = used + window;
        _tellsRoom = true;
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
            if (_writeError is not null || _ends)
            {
                if (array is not null)
                    ArrayPool<byte>.Shared.Return(array);
                throw _writeError is null ? new InvalidOperationException("The stream has ended.") : new IOException(_writeError.Message, _writeError);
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
                    _goesOnAt = array is null ? _out.Written - MostAhead / 2 : _out.Written;
                    room = _written.Wait();
                    isFollowed = false;
                }
            }

            _ends = isLast;
            link.Queue(this);
        }

        if (!isFollowed)
            link.Wake();
        return room;
    }

    private long _goesOnAt; // once the client has all up to there, whoever waits writes on

    public void AbortRead(long error)
    {
        lock (link.Hold)
        {
            if (_isReadOver || _isEnded)
                return;
            if (_finalSize < 0)
                _stopError = error; // else, all of it is known, if not there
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
            _isDisposed = true;
            TakeBack();
            if (!_ends)
                Reset((long)Http3Error.RequestCancelled, GivenUp("server"));
            if (window > 0 && !_isEnded && !_isReadOver)
            {
                if (_finalSize < 0)
                    _stopError = (long)Http3Error.RequestCancelled;
                EndRead(GivenUp("server"));
                link.Queue(this);
            }

            link.Settle(this);
        }

        link.Wake();
        return default;
    }

    // ---- What the client does ------------------------------------------------------------------------------------

    /// <summary>Whether both ends have said all that they had to, the client has all that it was sent, and nobody serves it: it may be forgotten.</summary>
    public bool IsOver => _isDisposed && (window == 0 || (_finalSize >= 0 && (_isReadOver || _isEnded))) && (!_sends || _hasResetArrived || (_hasEndArrived && _out.Acknowledged == _out.Written));

    public void Take(long offset, ReadOnlySpan<byte> bytes, bool isLast)
    {
        long end = offset + bytes.Length;
        See(end, isLast);
        if (_isReadOver)
        {
            link.Settle(this);
            return;
        }

        if (!link.MayKeep)
        {
            if (_finalSize < 0)
                _stopError = (long)Http3Error.ExcessiveLoad;
            EndRead(new IOException("There is no memory left for what the client sends."));
            link.Queue(this);
            link.Settle(this);
            return;
        }

        _in.Write(offset, bytes);
        if (_in.Ready > _in.Read || _in.Ready == _finalSize)
            _readable.Set();
    }

    /// <summary>The client has sent up to there, and may be no more: it has to hold to what it was told, and to what it said itself.</summary>
    private void See(long end, bool isLast)
    {
        if (end >= 1L << 62)
            throw new QuicException(QuicError.FrameEncoding, "A stream is longer than any may be.");
        if ((_finalSize >= 0 && end > _finalSize) || (isLast && end < _came)) // which is its final size, once that is known
            throw new QuicException(QuicError.FinalSize, "A stream has two ends.");
        if (end > _allowed)
            throw new QuicException(QuicError.FlowControl, "The client sends more on a stream than it may.");
        if (end > _came)
        {
            link.Count(end - _came);
            if (_isReadOver)
                link.Consume(end - _came); // nobody will
            _came = end;
        }

        if (isLast)
            _finalSize = end;
    }

    /// <summary>The client sends no more, and what it sent may not come.</summary>
    public void TakeReset(long finalSize)
    {
        See(finalSize, isLast: true);
        if (!_isReadOver && _in.Ready < finalSize)
        {
            EndRead(GivenUp("client"));
            _departure.Tell(); // its request will never be whole
        }

        link.Settle(this);
    }

    /// <summary>Nothing more is read. What came counts as if it had been: the client has its room back for other streams.</summary>
    private void EndRead(IOException error)
    {
        link.Consume(_came - _in.Read + _givenLength);
        _isReadOver = true;
        _tellsRoom = false;
        _readError = error;
        _in.Release();
        _readable.Set();
    }

    /// <summary>The client reads no more: what it was sent is of no use, and it is told where that ends.</summary>
    public void TakeStop(long error) => Reset(error, GivenUp("client"));

    private void Reset(long error, IOException reason)
    {
        if (_isReset || !_sends || (_hasEndArrived && _out.Acknowledged == _out.Written))
            return;
        (_isReset, _tellsReset, _resetError, _writeError) = (true, true, error, reason);
        _departure.Tell();
        ReleaseOut();
        link.Queue(this);
    }

    private void ReleaseOut()
    {
        int cost = _out.Cost;
        _out.Release();
        link.KeepsNoMore(cost);
        _written.Set(_writeError);
    }

    public void Allow(long most)
    {
        if (most <= _maySend)
            return;
        _maySend = most;
        link.Queue(this);
    }

    /// <summary>The connection is over, for a reason.</summary>
    public void Cut(IOException reason)
    {
        _readError ??= reason;
        _writeError ??= reason;
        _isReadOver = _isReset = true;
        _departure.Tell();
        _in.Release();
        ReleaseOut();
        _readable.Set();
    }

    // ---- What it sends ---------------------------------------------------------------------------------------------

    /// <summary>Whether something would leave now.</summary>
    public bool HasToSend => _stopError >= 0 || _tellsRoom || _tellsReset || HasData;

    private bool HasData => !_isReset && _sends && (_out.HasToSend(Math.Min(_maySend, _out.Sent + link.MaySend)) || (_ends && !_hasSentEnd && _out.Sent == _out.Written));

    /// <summary>Writes what there is room for, and what of that is to be told again if it is lost.</summary>
    public void Write(ref FrameWriter writer, Recovery sent)
    {
        if (_stopError >= 0 && writer.Left >= FrameWriter.MostOf(2))
        {
            writer.Byte(FrameType.StopSending);
            writer.Number(id);
            writer.Number(_stopError);
            sent.Add(QuicLink.Application, new Sent(Told.StreamStop, this, _stopError));
            _stopError = -1;
        }

        if (_tellsRoom && writer.Left >= FrameWriter.MostOf(2))
        {
            writer.Byte(FrameType.MaxStreamData);
            writer.Number(id);
            writer.Number(_allowed);
            sent.Add(QuicLink.Application, new Sent(Told.StreamRoom, this, _allowed));
            _tellsRoom = false;
        }

        if (_tellsReset && writer.Left >= FrameWriter.MostOf(3))
        {
            writer.Byte(FrameType.ResetStream);
            writer.Number(id);
            writer.Number(_resetError);
            writer.Number(_out.Sent);
            sent.Add(QuicLink.Application, new Sent(Told.StreamReset, this));
            _tellsReset = false;
        }

        while (HasData && WriteData(ref writer, sent))
        {
        }
    }

    private bool WriteData(ref FrameWriter writer, Recovery sent)
    {
        const int LengthSize = 2, LeastData = 16;
        int header = 1 + FrameWriter.SizeOf(id) + FrameWriter.SizeOf(_out.Written) + LengthSize;
        if (writer.Left < header + LeastData)
            return false;
        long before = _out.Sent;
        (long offset, int length) = _out.Next(writer.Left - header, Math.Min(_maySend, before + link.MaySend));
        link.Spend(_out.Sent - before);
        bool isLast = _ends && offset + length == _out.Written;
        _hasSentEnd |= isLast;
        writer.Byte((byte)(FrameType.Stream | FrameType.StreamHasOffset | FrameType.StreamHasLength | (isLast ? FrameType.StreamEnds : 0)));
        writer.Number(id);
        writer.Number(offset);
        int lengthAt = writer.Length;
        writer.Reserve(LengthSize);
        writer.WriteShortAt(lengthAt, length);
        _out.CopyTo(offset, writer.Reserve(length));
        sent.Add(QuicLink.Application, new Sent(Told.StreamData, this, offset, offset + length, isLast));
        return true;
    }

    /// <summary>The client has this.</summary>
    public void Acknowledge(in Sent told)
    {
        switch (told.What)
        {
            case Told.StreamData when !_isReset:
                int cost = _out.Cost;
                _out.Acknowledge(told.Start, told.End);
                link.KeepsNoMore(cost - _out.Cost);
                if (_out.Acknowledged >= _goesOnAt)
                    _written.Set();
                _hasEndArrived |= told.IsLast;
                _hasSentEnd |= told.IsLast; // though it was taken for lost
                break;
            case Told.StreamReset:
                _hasResetArrived = true;
                break;
        }

        link.Settle(this);
    }

    /// <summary>This did not come: it is told again, unless something else has made it useless.</summary>
    public void Lose(in Sent told)
    {
        switch (told.What)
        {
            case Told.StreamData when !_isReset:
                _out.Lose(told.Start, told.End);
                if (told.IsLast && !_hasEndArrived)
                    _hasSentEnd = false;
                break;
            case Told.StreamReset:
                _tellsReset = !_hasResetArrived;
                break;
            case Told.StreamStop when _finalSize < 0:
                _stopError = told.Start;
                break;
            case Told.StreamRoom when told.Start == _allowed && _finalSize < 0 && !_isReadOver:
                _tellsRoom = true;
                break;
        }

        if (HasToSend)
            link.Queue(this);
    }
}
