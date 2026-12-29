using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>
/// A connection of QUIC, the server's end (RFC 9000), without a network nor a clock: datagrams go in by <see cref="Receive"/>, and those to be sent come out of
/// <see cref="Write"/>, one after the other until there is none. HTTP/3 is served over it by <see cref="IQuicConnection"/>.
/// </summary>
/// <remarks>
/// Whoever carries it and whoever serves its streams may be many threads: one lock is over all of it, and nobody who waits goes on while it is held. Times are in
/// microseconds, from any beginning.
/// </remarks>
internal sealed class QuicLink : IQuicConnection, IHandshakeCarrier, IDisposable
{
    /// <summary>The bytes of a datagram that every path takes (RFC 9000, 14).</summary>
    public const int LeastDatagram = 1200;

    private const int LeastPacket = 100;               // worth to be begun behind another
    private const int MostCrypto = 64 * 1024;          // of TLS, that came before what goes first
    private const int MostCopied = 512 * 1024;         // of what is written: past that, who writes lends it, and waits until the client has it
    private const int MostRanges = 32;                 // of numbers that came, with holes between them
    private const int AckDelay = 25_000;               // microseconds, which is what a client expects unless it is told otherwise
    private const int Initial = 0, Handshake = 1, Application = 2;

    /// <summary>A row of numbers, and what goes with it: the packets of the hellos, of the rest of the handshake, or of all that follows (RFC 9000, 12.3).</summary>
    private sealed class Space : IDisposable
    {
        public PacketKeys? Keys;
        public readonly Outgoing Crypto = new();
        public readonly Incoming CryptoCame = new();
        public readonly SentPackets Sent = new();
        public long Heard = PacketNumber.None;    // the largest that the client said to have

        public readonly Ranges Came = new();
        public long Floor;                        // below it, no packet is taken any more
        public long Largest = PacketNumber.None, LargestAt;
        public int ToAcknowledge;                 // packets that want it
        public long AcknowledgeBy = long.MaxValue;
        public bool IsOver;

        public void Dispose()
        {
            IsOver = true;
            Keys?.Dispose();
            Keys = null;
            Crypto.Release();
            CryptoCame.Release();
        }
    }

    private enum State
    {
        Open,
        Closing, // the server has said that it is over
        Drained, // the client has: nothing more is said
    }

    private readonly QuicLimits _limits;
    private readonly Action _wake;
    private readonly byte[] _firstDestination, _name, _firstSource;
    private readonly ServerHandshake _tls;
    private readonly bool _spins = RandomNumberGenerator.GetInt32(2) == 1;

    private readonly Space[] _spaces = [new(), new(), new()];
    private ApplicationKeys? _keys;
    private TransportParameters? _theirs;
    private bool _isAgreed;                       // the handshake is over
    private bool _isReachable;                    // the client is where it says
    private long _bytesCame, _bytesSent;          // until then: it is sent three times as many at the most

    // How the client is named, and how it may be named instead
    private byte[] _client;
    private long _clientSequence, _retiredBefore;
    private (long Sequence, byte[] Name)? _spare;
    private readonly Queue<long> _retired = new(); // that are not used any more, for the client to know

    // The end
    private State _state;
    private long _error;
    private bool _isApplicationError, _tellsEnd;
    private string _reason = "";
    private long _cameSince, _nextAnswer = 1;     // datagrams, once it is over

    // All of the streams
    private readonly Dictionary<long, QuicStream> _streams = [];
    private readonly Queue<QuicStream> _toSend = new(), _begun = new();
    private readonly Signal _begins = new(goesOnElsewhere: true), _mayOpen = new(goesOnElsewhere: true);
    private long _requests, _others, _ours;       // that were begun
    private long _requestsOver, _othersOver;      // of the client's
    private long _requestsAllowed, _othersAllowed, _oursAllowed;
    private long _came, _consumed, _allowed;      // bytes of the client, on all of them
    private long _sent, _maySend;                 // and of the server
    private int _copied;
    private bool _tellsRoom, _tellsRequests, _tellsOthers, _tellsAgreed;
    private readonly Queue<ulong> _challenges = new(); // to be given back

    /// <param name="offer">What the client may agree on, and the protocol above.</param>
    /// <param name="first">The packet that begins the connection: an Initial, whose name for the server is of 8 bytes at least.</param>
    /// <param name="name">How the server names itself: a client puts it in all of its packets.</param>
    /// <param name="resetToken">What ends the connection when the server has forgotten that name.</param>
    /// <param name="limits">What the client may do.</param>
    /// <param name="wake">Called when there is something to send that no datagram has brought about. It is not to call this back before it returns.</param>
    public QuicLink(TlsOffer offer, in PacketHeader first, ReadOnlySpan<byte> name, ReadOnlySpan<byte> resetToken, in QuicLimits limits, Action wake)
    {
        (_limits, _wake) = (limits, wake);
        (_firstDestination, _name, _client) = (first.Destination.ToArray(), name.ToArray(), first.Source.ToArray());
        _firstSource = _client;
        (_requestsAllowed, _othersAllowed, _allowed) = (limits.Streams, limits.OneWayStreams, limits.ConnectionWindow);
        _spaces[Initial].Keys = PacketKeys.OfInitial(first.Destination);
        _tls = new ServerHandshake(offer, this, TransportParameters.Write(first.Destination, name, resetToken, limits));
    }

    /// <summary>What is held while anything of the connection is looked at.</summary>
    public Lock Hold { get; } = new();

    /// <summary>Whether the client and the server agreed: the streams may be served.</summary>
    public bool IsAgreed => _isAgreed;

    /// <summary>Whether it is over, for either end.</summary>
    public bool IsOver => _state != State.Open;

    /// <summary>When <see cref="Write"/> has something to send though nothing happens until then.</summary>
    public long SendBy
    {
        get
        {
            lock (Hold)
                return _state == State.Open ? _spaces[Application].AcknowledgeBy : long.MaxValue;
        }
    }

    public void Wake() => _wake();

    // ---- What comes ------------------------------------------------------------------------------------------------

    /// <summary>A datagram for this connection. Its packets are opened where they lie.</summary>
    /// <exception cref="CryptographicException">The server cannot sign: the client is told that it is not its doing.</exception>
    public void Receive(Span<byte> datagram, long now)
    {
        lock (Hold)
        {
            _bytesCame += datagram.Length;
            if (_state != State.Open)
            {
                _cameSince++; // the client may not have heard
                return;
            }

            try
            {
                bool isPadded = datagram.Length >= LeastDatagram;
                for (Span<byte> rest = datagram; _state == State.Open && PacketHeader.TryRead(rest, _name.Length, out PacketHeader header); rest = rest[header.Length..])
                {
                    if (header.Destination.SequenceEqual(_name) || (!_isReachable && header.Destination.SequenceEqual(_firstDestination)))
                        Take(rest[..header.Length], header, isPadded, now);
                }
            }
            catch (QuicException e)
            {
                End((long)e.Error, isApplication: false, e.Message);
            }
            catch (TlsException e)
            {
                End((long)QuicError.Crypto + (int)e.Alert, isApplication: false, e.Message);
            }
            catch (CryptographicException)
            {
                End((long)QuicError.Internal, isApplication: false, "");
                throw;
            }
        }
    }

    private void Take(Span<byte> packet, in PacketHeader header, bool isPadded, long now)
    {
        int at = header.Kind switch { PacketKind.Initial => Initial, PacketKind.Handshake => Handshake, PacketKind.OneRtt => Application, _ => -1 };
        if (at < 0 || (at == Initial && !isPadded) || (at != Application && !header.Source.SequenceEqual(_firstSource)))
            return; // what is sent too early is not taken, nor is a hello that asks for more than it brings (RFC 9000, 14.1)
        Space space = _spaces[at];
        long number;
        ReadOnlySpan<byte> payload;
        if (at == Application)
        {
            if (!_isAgreed || !_keys!.TryOpen(packet, header.NumberAt, space.Largest, out number, out payload))
                return; // before that, who sends it is not sure (RFC 9001, 5.7): it comes again
        }
        else if (space.Keys is null || !space.Keys.TryOpen(packet, header.NumberAt, space.Largest, out number, out payload))
        {
            return;
        }

        if (number < space.Floor || space.Came.Has(number, number + 1))
            return; // it came already
        if (at == Handshake && !_isReachable)
        {
            _isReachable = true; // it has read what was sent there
            _spaces[Initial].Dispose();
        }

        if (payload.IsEmpty)
            throw new QuicException(QuicError.ProtocolViolation, "A packet holds nothing.");
        bool isEliciting = TakeFrames(at, payload);
        if (!space.IsOver)
            Note(space, at, number, isEliciting, now);
    }

    /// <summary>Remembers that the packet came, and when the client is to hear of it.</summary>
    private static void Note(Space space, int at, long number, bool isEliciting, long now)
    {
        bool isInOrder = number == space.Largest + 1;
        space.Came.Add(number, number + 1);
        if (space.Came.Count > MostRanges)
        {
            space.Floor = space.Came[0].End;
            space.Came.RemoveBelow(space.Floor);
        }

        if (number > space.Largest)
            (space.Largest, space.LargestAt) = (number, now);
        if (!isEliciting)
            return;
        space.ToAcknowledge++;
        space.AcknowledgeBy = at != Application || !isInOrder || space.ToAcknowledge >= 2 ? now : now + AckDelay;
    }

    /// <summary>Gives whether the packet wants to be acknowledged: that is, whether it does anything but that itself.</summary>
    private bool TakeFrames(int at, ReadOnlySpan<byte> payload)
    {
        bool isEliciting = false;
        var reader = new FrameReader(payload);
        while (!reader.IsAtEnd && _state == State.Open)
        {
            byte type = reader.Type();
            if (type > FrameType.HandshakeDone)
                throw new QuicException(QuicError.FrameEncoding, "A frame is of a type that there is not.");
            if (at != Application && type is not (FrameType.Padding or FrameType.Ping or FrameType.Ack or FrameType.AckWithEcn or FrameType.Crypto or FrameType.Close))
                throw new QuicException(QuicError.ProtocolViolation, "A frame comes before the end of the handshake.");
            isEliciting |= type is not (FrameType.Padding or FrameType.Ack or FrameType.AckWithEcn or FrameType.Close or FrameType.CloseByApplication);
            switch (type)
            {
                case FrameType.Padding:
                    reader.SkipPadding();
                    break;
                case FrameType.Ping:
                    break;
                case FrameType.Ack or FrameType.AckWithEcn:
                    TakeAcknowledgment(at, ref reader, type == FrameType.AckWithEcn);
                    break;
                case FrameType.Crypto:
                    TakeCrypto(at, reader.Number(), reader.Take(reader.Number()));
                    if (_spaces[at].IsOver)
                        return false; // the client goes on by other keys, and what else is there is of no use
                    break;
                case FrameType.Close or FrameType.CloseByApplication:
                    End(0, isApplication: false, "");
                    _state = State.Drained;
                    break;
                case >= FrameType.Stream and < FrameType.MaxData:
                    TakeStream(type, ref reader);
                    break;
                case FrameType.ResetStream:
                    QuicStream? given = Find(reader.Number(), comes: true);
                    reader.Number();
                    long finalSize = reader.Number();
                    given?.TakeReset(finalSize);
                    break;
                case FrameType.StopSending:
                    QuicStream? stopped = Find(reader.Number(), comes: false);
                    long error = reader.Number();
                    stopped?.TakeStop(error);
                    break;
                case FrameType.MaxData:
                    Allow(reader.Number());
                    break;
                case FrameType.MaxStreamData:
                    QuicStream? allowed = Find(reader.Number(), comes: false);
                    long most = reader.Number();
                    allowed?.Allow(most);
                    break;
                case FrameType.MaxStreams or FrameType.MaxOneWayStreams:
                    long streams = StreamCount(ref reader);
                    if (type == FrameType.MaxOneWayStreams && streams > _oursAllowed) // the server begins no others
                    {
                        _oursAllowed = streams;
                        _mayOpen.Set();
                    }

                    break;
                case FrameType.DataBlocked:
                    reader.Number(); // it was told what it may send, or will be when that is read
                    break;
                case FrameType.StreamDataBlocked:
                    Find(reader.Number(), comes: true);
                    reader.Number();
                    break;
                case FrameType.StreamsBlocked or FrameType.OneWayStreamsBlocked:
                    StreamCount(ref reader);
                    break;
                case FrameType.NewConnectionId:
                    TakeName(ref reader);
                    break;
                case FrameType.PathChallenge:
                    ulong challenge = BitConverter.ToUInt64(reader.Take(sizeof(ulong)));
                    if (_challenges.Count < 4) // it asks again if it wants more
                        _challenges.Enqueue(challenge);
                    break;
                case FrameType.PathResponse:
                    reader.Take(sizeof(ulong));
                    throw new QuicException(QuicError.ProtocolViolation, "The client answers what it was not asked.");
                case FrameType.RetireConnectionId: // it has one name of the server, that this packet was sent to
                case FrameType.NewToken:
                case FrameType.HandshakeDone:
                    throw new QuicException(QuicError.ProtocolViolation, "A frame is not a client's to send.");
            }
        }

        return isEliciting;
    }

    private static long StreamCount(ref FrameReader reader)
    {
        const long Most = 1L << 60;
        long count = reader.Number();
        return count <= Most ? count : throw new QuicException(QuicError.FrameEncoding, "There are not as many streams.");
    }

    /// <summary>
    /// Another name of the client (RFC 9000, 19.15). One is kept beside the one that is used, as many as a client gives that was told nothing. The server goes on with the first
    /// that it had, until the client wants it given up.
    /// </summary>
    private void TakeName(ref FrameReader reader)
    {
        const int ResetToken = 16;
        long sequence = reader.Number(), before = reader.Number();
        int length = reader.Take(1)[0];
        if (length is 0 or > PacketHeader.MostId || before > sequence)
            throw new QuicException(QuicError.FrameEncoding, "A name is none.");
        byte[] name = reader.Take(length).ToArray();
        reader.Take(ResetToken);
        if (_firstSource.Length == 0)
            throw new QuicException(QuicError.ProtocolViolation, "The client has no name, and gives another.");
        if (sequence == _clientSequence || sequence == _spare?.Sequence)
            return; // it comes twice
        if (sequence < _retiredBefore)
        {
            Retire(sequence);
            return;
        }

        _retiredBefore = Math.Max(_retiredBefore, before);
        if (_spare is { } spare && spare.Sequence < _retiredBefore)
        {
            Retire(spare.Sequence);
            _spare = null;
        }

        if (_clientSequence < _retiredBefore)
        {
            Retire(_clientSequence);
            if (_spare is { } next)
                (_clientSequence, _client, _spare) = (next.Sequence, next.Name, (sequence, name));
            else
                (_clientSequence, _client) = (sequence, name);
        }
        else if (_spare is null)
        {
            _spare = (sequence, name);
        }
        else
        {
            throw new QuicException(QuicError.ConnectionIdLimit, "The client gives more names than are kept.");
        }
    }

    private void Retire(long sequence)
    {
        const int Most = 32;
        if (_retired.Count >= Most)
            throw new QuicException(QuicError.ConnectionIdLimit, "The client changes its name all the time.");
        _retired.Enqueue(sequence);
    }

    private void TakeCrypto(int at, long offset, ReadOnlySpan<byte> bytes)
    {
        Space space = _spaces[at];
        if (offset + bytes.Length - space.CryptoCame.Read > MostCrypto)
            throw new QuicException(QuicError.CryptoBufferExceeded, "What TLS says has holes that are too large.");
        space.CryptoCame.Write(offset, bytes);
        ReadOnlySpan<byte> ready = space.CryptoCame.Bytes;
        if (ready.IsEmpty)
            return;
        if (at == Application)
            throw new TlsException(TlsAlert.UnexpectedMessage, "TLS has nothing to say once it is over."); // new keys are QUIC's to take (RFC 9001, 6)
        _tls.Receive((TlsLevel)at, ready);
        if (!space.IsOver)
            space.CryptoCame.Consume(ready.Length);
        if (_theirs is null && _tls.Level != TlsLevel.Hello)
        {
            _theirs = TransportParameters.Read(_tls.ClientQuicParameters, _firstSource);
            (_maySend, _oursAllowed) = (_theirs.MaxData, _theirs.MaxOneWayStreams);
        }

        if (!_tls.IsOver)
            return;
        _isAgreed = _tellsAgreed = _keys!.IsConfirmed = true;
        _spaces[Handshake].Dispose(); // the client is told that all is well, and needs to hear nothing else of it
        _tls.Dispose();
        _mayOpen.Set();
    }

    void IHandshakeCarrier.Send(TlsLevel level, ReadOnlySpan<byte> messages) => _spaces[(int)level].Crypto.Write(messages);

    void IHandshakeCarrier.Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret)
    {
        if (level == TlsLevel.Handshake)
            _spaces[Handshake].Keys = PacketKeys.OfHandshake(clientSecret, serverSecret);
        else
            _keys = new ApplicationKeys(clientSecret, serverSecret);
    }

    // ---- What the client has ---------------------------------------------------------------------------------------

    private void TakeAcknowledgment(int at, ref FrameReader reader, bool hasEcn)
    {
        Space space = _spaces[at];
        long largest = reader.Number();
        reader.Number(); // the delay, for who times it
        long count = reader.Number(), start = largest - reader.Number();
        if (largest >= space.Sent.Next)
            throw new QuicException(QuicError.ProtocolViolation, "The client has packets that were not sent.");
        TakeAcknowledged(space, start, largest);
        for (; count > 0; count--)
        {
            long end = start - reader.Number() - 2, length = reader.Number();
            if (end < 0)
                throw NoNumber();
            start = end - length;
            TakeAcknowledged(space, start, end);
        }

        if (hasEcn)
        {
            for (int i = 0; i < 3; i++)
                reader.Number();
        }

        space.Sent.Trim();
        space.Heard = Math.Max(space.Heard, largest);
        if (at == Application)
            _keys!.Acknowledge(largest);
    }

    private static QuicException NoNumber() => new(QuicError.FrameEncoding, "The client has packets of a number below 0.");

    private void TakeAcknowledged(Space space, long start, long end)
    {
        if (start < 0)
            throw NoNumber();
        for (long number = Math.Max(start, space.Sent.First); number <= end; number++)
        {
            if (!space.Sent.TryTake(number, out long first, out int count))
                continue;
            for (long told = first; told < first + count; told++)
                Acknowledge(space, space.Sent[told]);
        }
    }

    private void Acknowledge(Space space, in Sent told)
    {
        switch (told.What)
        {
            case Told.Acknowledgment: // the client knows of those, and need not hear of them again
                space.Floor = Math.Max(space.Floor, told.Start + 1);
                space.Came.RemoveBelow(space.Floor);
                break;
            case Told.Crypto:
                space.Crypto.Acknowledge(told.Start, told.End);
                break;
            default:
                told.Stream?.Acknowledge(told);
                break;
        }
    }

    // ---- The streams -------------------------------------------------------------------------------------------------

    /// <summary>A stream that the client speaks of, or null: it is over. One that it has not begun begins now, and those before it (RFC 9000, 3.2).</summary>
    /// <param name="id">Which one.</param>
    /// <param name="comes">Whether it is spoken of what the client sends there, or of what it is sent.</param>
    private QuicStream? Find(long id, bool comes)
    {
        bool isOurs = (id & 1) != 0, isOneWay = (id & 2) != 0;
        long index = id >> 2;
        if ((isOurs && (!isOneWay || index >= _ours)) || (isOneWay && isOurs == comes))
            throw new QuicException(QuicError.StreamState, "A stream is not the client's to speak of.");
        if (!isOurs)
        {
            ref long begun = ref isOneWay ? ref _others : ref _requests;
            if (index >= (isOneWay ? _othersAllowed : _requestsAllowed))
                throw new QuicException(QuicError.StreamLimit, "The client begins more streams than it may.");
            for (; begun <= index; begun++)
                Begin(new QuicStream(this, (begun << 2) | (isOneWay ? 2L : 0), isOneWay ? _limits.OneWayStreamWindow : _limits.StreamWindow, isOneWay ? -1 : _theirs!.MaxStreamData));
        }

        return _streams.GetValueOrDefault(id);
    }

    private void Begin(QuicStream stream)
    {
        _streams.Add(stream.Id, stream);
        _begun.Enqueue(stream);
        _begins.Set();
    }

    private void TakeStream(byte type, ref FrameReader reader)
    {
        QuicStream? stream = Find(reader.Number(), comes: true);
        long offset = (type & FrameType.StreamHasOffset) != 0 ? reader.Number() : 0;
        ReadOnlySpan<byte> bytes = reader.Take((type & FrameType.StreamHasLength) != 0 ? reader.Number() : reader.Left);
        stream?.Take(offset, bytes, (type & FrameType.StreamEnds) != 0);
    }

    /// <summary>The client sends so many bytes more, on one stream or another.</summary>
    public void Count(long bytes)
    {
        _came += bytes;
        if (_came > _allowed)
            throw new QuicException(QuicError.FlowControl, "The client sends more than it may.");
    }

    /// <summary>So many were read, or will never be. Gives whether the client is to be told that it may go on.</summary>
    public bool Consume(long bytes)
    {
        _consumed += bytes;
        if (_consumed + _limits.ConnectionWindow - _allowed < _limits.ConnectionWindow / 2)
            return false;
        _allowed = _consumed + _limits.ConnectionWindow;
        return _tellsRoom = true;
    }

    /// <summary>What may still be sent, on all of the streams together.</summary>
    public long MaySend => _maySend - _sent;

    public void Spend(long bytes) => _sent += bytes;

    private void Allow(long most)
    {
        if (most <= _maySend)
            return;
        bool wasShort = _sent == _maySend;
        _maySend = most;
        if (!wasShort)
            return;
        foreach (QuicStream stream in _streams.Values)
            Queue(stream);
    }

    /// <summary>Whether what is written may be copied, for its writer to go on.</summary>
    public bool TryCopy(int bytes)
    {
        if (_copied + bytes > MostCopied)
            return false;
        _copied += bytes;
        return true;
    }

    public void Uncopy(int bytes) => _copied -= bytes;

    /// <summary>The stream may have something to send. It has its turn behind the others.</summary>
    public void Queue(QuicStream stream)
    {
        if (stream.IsQueued || !stream.HasToSend || _state != State.Open)
            return;
        stream.IsQueued = true;
        _toSend.Enqueue(stream);
    }

    /// <summary>Forgets the stream if it is over: the client may begin another then. It is told of several at a time.</summary>
    public void Settle(QuicStream stream)
    {
        if (!stream.IsOver || !_streams.Remove(stream.Id) || (stream.Id & 1) != 0)
            return;
        if (stream.IsBidirectional)
        {
            if (++_requestsOver + _limits.Streams - _requestsAllowed < Math.Max(1, _limits.Streams / 4))
                return;
            _requestsAllowed = _requestsOver + _limits.Streams;
            _tellsRequests = true;
        }
        else
        {
            _othersAllowed = ++_othersOver + _limits.OneWayStreams;
            _tellsOthers = true;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<IQuicStream?> AcceptAsync()
    {
        while (true)
        {
            ValueTask next;
            lock (Hold)
            {
                if (_state != State.Open)
                    return null;
                if (_begun.TryDequeue(out QuicStream? stream))
                    return stream;
                next = _begins.Wait();
            }

            await next.ConfigureAwait(false);
        }
    }

    public async ValueTask<IQuicStream> OpenAsync()
    {
        while (true)
        {
            ValueTask room;
            lock (Hold)
            {
                if (_state != State.Open)
                    throw new IOException("The connection is over.");
                if (_isAgreed && _ours < _oursAllowed)
                {
                    var stream = new QuicStream(this, (_ours++ << 2) | 3, window: 0, _theirs!.MaxOneWayStreamData);
                    _streams.Add(stream.Id, stream);
                    return stream;
                }

                room = _mayOpen.Wait();
            }

            await room.ConfigureAwait(false);
        }
    }

    // ---- What leaves -------------------------------------------------------------------------------------------------

    /// <summary>Writes a datagram for the client. Gives its length, or 0: there is nothing to send, or nothing may be sent now.</summary>
    /// <param name="datagram">Where it goes, in <see cref="LeastDatagram"/> bytes at least.</param>
    /// <param name="now">The time.</param>
    public int Write(Span<byte> datagram, long now)
    {
        lock (Hold)
        {
            int most = Math.Min(datagram.Length, LeastDatagram);
            if (_state == State.Drained || (!_isReachable && 3 * _bytesCame - _bytesSent < most))
                return 0; // who says that it is elsewhere would have it sent there (RFC 9000, 8.1)
            int length = 0;
            bool isPadded = false;
            if (_state == State.Closing)
                return WriteEnd(datagram[..most], now);
            for (int at = Initial; at <= Application && most - length >= LeastPacket; at++)
            {
                if (!HasToSend(at, now))
                    continue;
                try
                {
                    length += WritePacket(at, datagram[length..most], IsLast(at, now), ref isPadded, now);
                }
                catch (QuicException e) // its keys are worn, and nothing can be said by others
                {
                    End((long)e.Error, isApplication: false, e.Message);
                    _state = State.Drained;
                    return 0;
                }
            }

            _bytesSent += length;
            return length;
        }
    }

    private bool IsLast(int at, long now)
    {
        for (int next = at + 1; next <= Application; next++)
        {
            if (HasToSend(next, now))
                return false;
        }

        return true;
    }

    private bool HasToSend(int at, long now)
    {
        Space space = _spaces[at];
        if (space.IsOver || (at == Application ? !_isAgreed : space.Keys is null))
            return false;
        return space.AcknowledgeBy <= now || space.Crypto.HasToSend(long.MaxValue)
            || (at == Application && (_tellsAgreed || _tellsRoom || _tellsRequests || _tellsOthers || _retired.Count > 0 || _challenges.Count > 0 || HasStreamToSend()));
    }

    /// <summary>Whether a stream has something to send. Those that had, and have no more, lose their turn.</summary>
    private bool HasStreamToSend()
    {
        while (_toSend.TryPeek(out QuicStream? first))
        {
            if (first.HasToSend)
                return true;
            _toSend.Dequeue();
            first.IsQueued = false;
        }

        return false;
    }

    /// <summary>Makes a packet of what there is to send of a row of numbers.</summary>
    private int WritePacket(int at, Span<byte> room, bool isLast, ref bool isPadded, long now)
    {
        Space space = _spaces[at];
        long number = space.Sent.Next;
        int numberLength = PacketNumber.LengthOf(number, space.Heard);
        if (numberLength > PacketNumber.MostBytes)
            return 0; // the client has not said anything for so long that it could not tell this one
        int numberAt = at == Application ? PacketHeader.WriteShort(room, _client, _spins, numberLength)
            : PacketHeader.WriteLong(room, at == Initial ? PacketKind.Initial : PacketKind.Handshake, _client, _name, numberLength);
        int payloadAt = numberAt + numberLength;
        var writer = new FrameWriter(room[payloadAt..^PayloadKey.Tag]);
        if (space.ToAcknowledge > 0 && space.Came.Count > 0)
            WriteAcknowledgment(space, at, ref writer, now);
        int before = writer.Length;
        WriteCrypto(space, ref writer);
        if (at == Application)
            WriteRest(ref writer, space.Sent);
        bool isEliciting = writer.Length > before;

        // A client drops an Initial that comes in less (14.1); and what is hidden by itself has to be long enough
        isPadded |= at == Initial && isEliciting;
        int length = Math.Max(payloadAt + writer.Length, numberAt + PacketNumber.MostBytes) + PayloadKey.Tag;
        if (isPadded && (isLast || room.Length - length < LeastPacket))
            length = room.Length;
        Span<byte> packet = room[..length];
        packet[(payloadAt + writer.Length)..^PayloadKey.Tag].Clear();
        if (at == Application)
            _keys!.Seal(packet, numberAt, numberLength, number);
        else
            space.Keys!.Seal(packet, numberAt, numberLength, number);
        space.Sent.Close(now, length, isEliciting);
        return length;
    }

    /// <summary>The packets that came, from the last one on (RFC 9000, 19.3).</summary>
    private static void WriteAcknowledgment(Space space, int at, ref FrameWriter writer, long now)
    {
        const int Exponent = 3; // of the delay: what a client expects unless it is told otherwise
        writer.Byte(FrameType.Ack);
        long largest = space.Came[space.Came.Count - 1].End - 1;
        writer.Number(largest);
        writer.Number(at == Application ? Math.Max(0, now - space.LargestAt) >> Exponent : 0);
        int last = space.Came.Count - 1, count = Math.Min(last, (writer.Left - FrameWriter.MostOf(2)) / FrameWriter.MostOf(2) / 2); // and room for something else
        writer.Number(count);
        writer.Number(space.Came[last].End - 1 - space.Came[last].Start);
        for (int i = last - 1; i >= last - count; i--)
        {
            writer.Number(space.Came[i + 1].Start - space.Came[i].End - 1);
            writer.Number(space.Came[i].End - 1 - space.Came[i].Start);
        }

        space.Sent.Add(new Sent(Told.Acknowledgment, Start: largest));
        (space.ToAcknowledge, space.AcknowledgeBy) = (0, long.MaxValue);
    }

    private static void WriteCrypto(Space space, ref FrameWriter writer)
    {
        const int LengthSize = 2;
        int header = 1 + FrameWriter.SizeOf(space.Crypto.Written) + LengthSize;
        while (space.Crypto.HasToSend(long.MaxValue) && writer.Left > FrameWriter.MostOf(2))
        {
            (long offset, int length) = space.Crypto.Next(writer.Left - header, long.MaxValue);
            writer.Byte(FrameType.Crypto);
            writer.Number(offset);
            int lengthAt = writer.Length;
            writer.Reserve(LengthSize);
            writer.WriteShortAt(lengthAt, length);
            space.Crypto.CopyTo(offset, writer.Reserve(length));
            space.Sent.Add(new Sent(Told.Crypto, Start: offset, End: offset + length));
        }
    }

    /// <summary>What only an open connection has to say: of itself first, then of its streams.</summary>
    private void WriteRest(ref FrameWriter writer, SentPackets sent)
    {
        Tell(ref writer, sent, ref _tellsAgreed, FrameType.HandshakeDone, Told.HandshakeDone, -1);
        Tell(ref writer, sent, ref _tellsRoom, FrameType.MaxData, Told.Room, _allowed);
        Tell(ref writer, sent, ref _tellsRequests, FrameType.MaxStreams, Told.Streams, _requestsAllowed);
        Tell(ref writer, sent, ref _tellsOthers, FrameType.MaxOneWayStreams, Told.OneWayStreams, _othersAllowed);
        while (_retired.Count > 0 && writer.Left > FrameWriter.MostOf(1))
        {
            long retired = _retired.Dequeue();
            writer.Byte(FrameType.RetireConnectionId);
            writer.Number(retired);
            sent.Add(new Sent(Told.RetiredId, Start: retired));
        }

        while (_challenges.Count > 0 && writer.Left > FrameWriter.MostOf(1))
        {
            writer.Byte(FrameType.PathResponse);
            BitConverter.TryWriteBytes(writer.Reserve(sizeof(ulong)), _challenges.Dequeue()); // and never again: who asked asks again
        }

        // The first in turn fills the packet; when it has more, the next packet is another's
        while (writer.Left > FrameWriter.MostOf(3) && HasStreamToSend())
        {
            QuicStream stream = _toSend.Dequeue();
            stream.IsQueued = false;
            int before = writer.Length;
            stream.Write(ref writer, sent);
            Queue(stream);
            if (writer.Length == before)
                return;
        }
    }

    private static void Tell(ref FrameWriter writer, SentPackets sent, ref bool tells, byte type, Told what, long value)
    {
        if (!tells || writer.Left < FrameWriter.MostOf(1))
            return;
        writer.Byte(type);
        if (value >= 0)
            writer.Number(value);
        sent.Add(new Sent(what, Start: value));
        tells = false;
    }

    // ---- The end -------------------------------------------------------------------------------------------------------

    public ValueTask CloseAsync(long error)
    {
        lock (Hold)
        {
            if (_state == State.Open)
                End(error, isApplication: true, "");
        }

        Wake();
        return default;
    }

    /// <summary>The connection is over: whoever waits for anything of it hears so, and the client is told why.</summary>
    private void End(long error, bool isApplication, string reason)
    {
        (_state, _error, _isApplicationError, _reason, _tellsEnd) = (State.Closing, error, isApplication, reason, true);
        var over = new IOException(reason.Length > 0 ? reason : "The connection is over.");
        foreach (QuicStream stream in _streams.Values)
            stream.Cut(over);
        _streams.Clear();
        _toSend.Clear();
        _begun.Clear();
        _begins.Set();
        _mayOpen.Set();
    }

    /// <summary>
    /// Tells the client that it is over, once, and again when it goes on, less and less often (RFC 9000, 10.2.1). Until it is sure that it has the last keys, it is told by all
    /// those that it may have (10.2.3).
    /// </summary>
    private int WriteEnd(Span<byte> datagram, long now)
    {
        if (!_tellsEnd)
        {
            if (_cameSince < _nextAnswer)
                return 0;
            _nextAnswer *= 2;
        }

        _tellsEnd = false;
        int length = 0;
        for (int at = Initial; at <= Application; at++)
        {
            Space space = _spaces[at];
            if (space.IsOver || (at == Application ? !_isAgreed : space.Keys is null))
                continue;
            Span<byte> room = datagram[length..];
            int numberLength = PacketNumber.MostBytes;
            int numberAt = at == Application ? PacketHeader.WriteShort(room, _client, _spins, numberLength)
                : PacketHeader.WriteLong(room, at == Initial ? PacketKind.Initial : PacketKind.Handshake, _client, _name, numberLength);
            var writer = new FrameWriter(room[(numberAt + numberLength)..^PayloadKey.Tag]);
            WriteEnd(ref writer, at);
            Span<byte> packet = room[..(numberAt + numberLength + writer.Length + PayloadKey.Tag)];
            if (at == Application)
                _keys!.Seal(packet, numberAt, numberLength, space.Sent.Next);
            else
                space.Keys!.Seal(packet, numberAt, numberLength, space.Sent.Next);
            space.Sent.Close(now, packet.Length, isEliciting: false);
            length += packet.Length;
        }

        _bytesSent += length;
        return length;
    }

    private void WriteEnd(ref FrameWriter writer, int at)
    {
        if (_isApplicationError && at == Application)
        {
            writer.Byte(FrameType.CloseByApplication);
            writer.Number(_error);
            writer.Number(0);
            return;
        }

        // What is of the application is not for a packet that everybody can read
        writer.Byte(FrameType.Close);
        writer.Number(_isApplicationError ? (long)QuicError.Application : _error);
        writer.Number(FrameType.Padding); // the frame that is wrong is not told
        writer.Number(_reason.Length);
        foreach (char one in _reason)
            writer.Byte((byte)one);
    }

    public void Dispose()
    {
        lock (Hold)
        {
            if (_state == State.Open)
                End(0, isApplication: false, "");
            _state = State.Drained;
            foreach (Space space in _spaces)
                space.Dispose();
            _keys?.Dispose();
            _tls.Dispose();
        }
    }
}
