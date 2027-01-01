using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Evariops.Http.Buffers;
using Evariops.Http.Http3;
using Evariops.Http.Protocol;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>
/// A connection of QUIC, the server's end (RFC 9000), without a network nor a clock: datagrams go in by <see cref="Receive"/>, and those to be sent come out of
/// <see cref="Write"/>, one after the other until there is none. That is to be asked after each datagram that came, when the connection wants it (<c>wake</c>), and at
/// <see cref="LookAt"/>, until <see cref="IsGone"/>. HTTP/3 is served over it by <see cref="IQuicConnection"/>.
/// </summary>
/// <remarks>
/// Whoever carries it and whoever serves its streams may be many threads: one lock is over all of it, and nobody who waits goes on while it is held. Times are in
/// microseconds, from any beginning.
/// </remarks>
internal sealed class QuicLink : IQuicConnection, IHandshakeCarrier, ITeller, IDisposable
{
    /// <summary>The bytes of a datagram that every path takes (RFC 9000, 14).</summary>
    public const int LeastDatagram = 1200;

    private const int LeastPacket = 100;               // worth to be begun behind another
    private const int LeastNumber = 2;                 // bytes: with one, a packet that 128 others overtake is taken for another
    private const int MostCrypto = 64 * 1024;          // of TLS, that came before what goes first
    private const int MostKept = 512 * 1024;           // of the arrays that what is written lies in: past that, who writes waits until the client has it
    private const int MostRanges = 32;                 // of numbers that came, with holes between them
    private const int AckDelay = 25_000;               // microseconds, which is what a client expects unless it is told otherwise
    private const int MostSpare = 32;                  // streams
    private const int MostSilent = 32;                 // packets that only acknowledge, before the client is made to say that it has them
    private const long MostHandshake = 10_000_000;     // microseconds
    private const int Several = 3;                     // times the patience for the client, for what is to outlast a packet that is late (RFC 9000, 10.2)

    /// <summary>The rows of numbers: the packets of the hellos, those of the rest of the handshake, and all that follow (RFC 9000, 12.3).</summary>
    public const int Initial = 0, Handshake = 1, Application = 2;

    /// <summary>What goes with a row of numbers. Of the packets that were sent, <see cref="Recovery"/> knows.</summary>
    private sealed class Space : IDisposable
    {
        public PacketKeys? Keys;
        public readonly Outgoing Crypto = new();
        public readonly Incoming CryptoCame = new();

        public readonly Ranges Came = new();
        public long Floor;                        // below it, no packet is taken any more
        public long Largest = PacketNumber.None, LargestAt;
        public int ToAcknowledge;                 // packets that want it
        public long AcknowledgeBy = long.MaxValue;
        public MarksTold Marked;                  // by routers, of those that came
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
        Drained, // the client has, or is not there: nothing more is said
    }

    private readonly QuicLimits _limits;
    private readonly Action _wake;
    private readonly byte[] _firstDestination, _name, _firstSource;
    private readonly ServerHandshake _tls;
    private readonly bool _spins = RandomNumberGenerator.GetInt32(2) == 1;

    private readonly Space[] _spaces = [new(), new(), new()];
    private readonly Recovery _recovery;
    private int _silent;                          // packets in a row that only acknowledge
    private bool _marks;                          // the datagram that is being made says that routers may mark it
    private ApplicationKeys? _keys;
    private TransportParameters? _theirs;
    private bool _isAgreed;                       // the handshake is over
    private readonly Paths _paths;                // where the client is

    // What the time brings
    private readonly long _agreeBy;
    private long _idleSince, _forgetAt = long.MaxValue, _sendAt = long.MaxValue, _goneAt = long.MaxValue;
    private bool _hasAsked;                       // the client is to answer something that was sent since it last said anything
    private volatile bool _isGone;

    // How the client is named, and how it may be named instead
    private byte[] _client;
    private long _clientSequence, _retiredBefore;
    private (long Sequence, byte[] Name)? _spare;
    private readonly Queue<long> _retired = new(); // that are not used any more, for the client to know

    private readonly TlsCryptography _cryptography;

    // The end
    private State _state;
    private long _error;
    private bool _isApplicationError, _tellsEnd;
    private string _reason = "";
    private long _cameSince, _nextAnswer = 1;     // datagrams, once it is over

    // All of the streams
    private readonly Dictionary<long, QuicStream> _streams = [];
    private readonly Queue<QuicStream> _toSend = new(), _begun = new();
    private readonly Stack<QuicStream> _spareStreams = new(); // that are over, and serve again
    private readonly Signal _begins = new(goesOnElsewhere: true), _mayOpen = new(goesOnElsewhere: true);
    private long _requests, _others, _ours;       // that were begun
    private long _requestsOver, _othersOver;      // of the client's
    private long _requestsAllowed, _othersAllowed, _oursAllowed;
    private long _came, _consumed, _allowed;      // bytes of the client, on all of them
    private long _sent, _maySend;                 // and of the server
    private int _kept;
    private HeldShare _share;                     // of what is copied, and of what came and was not read
    private bool _tellsRoom, _tellsRequests, _tellsOthers, _tellsAgreed;

    /// <param name="offer">What the client may agree on, and the protocol above.</param>
    /// <param name="first">The packet that begins the connection: an Initial, whose name for the server is of 8 bytes at least.</param>
    /// <param name="name">How the server names itself: a client puts it in all of its packets.</param>
    /// <param name="resetToken">What ends the connection when the server has forgotten that name.</param>
    /// <param name="limits">What the client may do.</param>
    /// <param name="beforeRetry">
    /// How the client named the server at first, if it was asked to begin again and has shown so that it is where it says; or nothing. Then <paramref name="first"/> has the
    /// name that the server gave itself.
    /// </param>
    /// <param name="now">The time.</param>
    /// <param name="wake">Called when there is something to send that no datagram has brought about. It is not to call this back before it returns.</param>
    /// <param name="path">Where the client is, if it may go elsewhere.</param>
    /// <param name="canMark">Whether whoever carries the datagrams can say to routers that they may mark them.</param>
    public QuicLink(TlsOffer offer, in PacketHeader first, ReadOnlySpan<byte> name, ReadOnlySpan<byte> resetToken, in QuicLimits limits, ReadOnlySpan<byte> beforeRetry, long now, Action wake, IPath? path = null, bool canMark = false)
    {
        _cryptography = offer.Cryptography;
        _recovery = new Recovery(this, canMark);
        (_agreeBy, _idleSince) = (now + MostHandshake, now);
        (_limits, _wake) = (limits, wake);
        (_firstDestination, _name, _client) = (first.Destination.ToArray(), name.ToArray(), first.Source.ToArray());
        _firstSource = _client;
        (_requestsAllowed, _othersAllowed, _allowed) = (limits.Streams, limits.OneWayStreams, limits.ConnectionWindow);
        _spaces[Initial].Keys = PacketKeys.OfInitial(offer.Cryptography, first.Destination);
        bool isReachable = !beforeRetry.IsEmpty;
        _paths = new Paths(path) { Here = { IsReachable = isReachable } };
        _tls = new ServerHandshake(offer, this, isReachable ? TransportParameters.Write(beforeRetry, first.Destination, name, resetToken, limits)
            : TransportParameters.Write(first.Destination, default, name, resetToken, limits));
    }

    /// <summary>What is held while anything of the connection is looked at.</summary>
    public Lock Hold { get; } = new();

    /// <summary>Whether the client and the server agreed: the streams may be served.</summary>
    public bool IsAgreed => _isAgreed;

    /// <summary>Why the handshake came to nothing, once it has.</summary>
    public TlsRefusal? Refusal { get; private set; }

    /// <summary>Whether it is over, and the client knows, or is not there to hear so. Whoever carries it sends all that <see cref="Write"/> gives before it asks.</summary>
    public bool IsOver
    {
        get
        {
            lock (Hold)
                return _state == State.Drained || (_state == State.Closing && !_tellsEnd);
        }
    }

    /// <summary>Whether nothing is to be known of it any more: no packet of it comes, or only some that are of no use. Whoever carries it forgets it.</summary>
    public bool IsGone => _isGone;

    /// <summary>When <see cref="Write"/> is to be asked though nothing happens until then: it may have something to send, or to end.</summary>
    public long LookAt
    {
        get
        {
            lock (Hold)
            {
                if (_state != State.Open)
                    return _goneAt == long.MaxValue ? 0 : _goneAt;
                long at = Math.Min(MayAnswer ? _spaces[Application].AcknowledgeBy : long.MaxValue, Math.Min(_sendAt, _forgetAt)); // what may not be sent waits for the client
                at = Math.Min(at, Math.Min(_recovery.LookAt(MayAnswer), Math.Min(_paths.LookAt, IdleUntil)));
                return _isAgreed ? at : Math.Min(at, _agreeBy);
            }
        }
    }

    /// <summary>Whether the client may be sent anything: who says that it is elsewhere would have it sent there (RFC 9000, 8.1).</summary>
    private bool MayAnswer => _paths.Here.Room >= LeastDatagram;

    /// <summary>When the connection is over if nothing goes on until then: what both ends said that they would wait at the most, but some packets may be lost meanwhile (10.1).</summary>
    private long IdleUntil
    {
        get
        {
            long most = _limits.IdleTimeout;
            if (_theirs is { MaxIdle: > 0 } theirs)
                most = Math.Min(most, theirs.MaxIdle);
            return _idleSince + Math.Max(1000 * most, Several * _recovery.Patience);
        }
    }

    public void Wake() => _wake();

    // ---- Who goes on -----------------------------------------------------------------------------------------------

    private readonly Queue<Signal> _raised = new(); // that are held back
    private bool _holdsBack;

    /// <summary>Whoever waits for that goes on: by another thread, or once the one that receives is done with what came, and says so (<see cref="GoOn"/>).</summary>
    public void Raise(Signal signal)
    {
        if (!_holdsBack)
            signal.Set();
        else if (signal.TryHoldBack())
            _raised.Enqueue(signal);
    }

    /// <summary>Whether anybody is held back.</summary>
    public bool HoldsBack
    {
        get
        {
            lock (Hold)
                return _raised.Count > 0;
        }
    }

    /// <summary>Who awaits this goes on with those that are held back.</summary>
    public ValueTask HoldBack(Signal signal)
    {
        lock (Hold)
        {
            ValueTask goesOn = signal.Wait();
            signal.TryHoldBack();
            _raised.Enqueue(signal);
            return goesOn;
        }
    }

    /// <summary>Whoever was held back goes on, and serves what came before this returns, unless it waits for something else: nothing of the connection is held meanwhile.</summary>
    /// <param name="here">False: another thread does all that.</param>
    public void GoOn(bool here = true)
    {
        while (true)
        {
            Signal? next;
            lock (Hold)
            {
                if (!_raised.TryDequeue(out next))
                    return;
            }

            next.GoOn(here);
        }
    }

    // ---- What comes ------------------------------------------------------------------------------------------------

    /// <summary>What routers have said of the packets of the client since the handshake: how full they are on its way here.</summary>
    public MarksTold Marked
    {
        get
        {
            lock (Hold)
                return _spaces[Application].Marked;
        }
    }

    /// <summary>The bytes of a datagram that is full, as far as is known of the path.</summary>
    public int DatagramSize
    {
        get
        {
            lock (Hold)
                return Full;
        }
    }

    private int Full => _paths.IsMeasured ? _recovery.Size.Value : LeastDatagram;

    /// <summary>Where the client is, as far as is known.</summary>
    public IPath? Path
    {
        get
        {
            lock (Hold)
                return _paths.Here.Name;
        }
    }

    /// <summary>A datagram for this connection. Its packets are opened where they lie.</summary>
    /// <param name="datagram">Its bytes.</param>
    /// <param name="now">The time.</param>
    /// <param name="from">Where it comes from, or null: from where the client is. Nobody goes elsewhere before the handshake is over.</param>
    /// <param name="mark">What routers say on it.</param>
    /// <param name="holdsBack">Whether whoever waited for what it brings goes on when <see cref="GoOn"/> is called, and not before.</param>
    /// <exception cref="CryptographicException">The server cannot sign: the client is told that it is not its doing.</exception>
    public void Receive(Span<byte> datagram, long now, IPath? from = null, Mark mark = Mark.None, bool holdsBack = false)
    {
        lock (Hold)
        {
            ClientPath path = _paths.Of(from);
            path.Came += datagram.Length;
            if (_state != State.Open)
            {
                _cameSince++; // the client may not have heard
                return;
            }

            _holdsBack = holdsBack;
            try
            {
                bool isPadded = datagram.Length >= LeastDatagram;
                for (Span<byte> rest = datagram; _state == State.Open && PacketHeader.TryRead(rest, _name.Length, out PacketHeader header); rest = rest[header.Length..])
                {
                    if (header.Destination.SequenceEqual(_name) || (!_spaces[Initial].IsOver && header.Destination.SequenceEqual(_firstDestination)))
                        Take(rest[..header.Length], header, isPadded, path, mark, now);
                }
            }
            catch (QuicException e)
            {
                End((long)e.Error, isApplication: false, e.Message);
            }
            catch (TlsException e)
            {
                if (!IsAgreed)
                    Refusal = TlsRefusal.Of(e);
                End((long)QuicError.Crypto + (int)e.Alert, isApplication: false, e.Message);
            }
            catch (CryptographicException)
            {
                End((long)QuicError.Internal, isApplication: false, "");
                throw;
            }
            finally
            {
                _holdsBack = false;
            }
        }
    }

    private void Take(Span<byte> packet, in PacketHeader header, bool isPadded, ClientPath path, Mark mark, long now)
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
        if (at == Handshake && !_spaces[Initial].IsOver)
        {
            _paths.Here.IsReachable = true; // it has read what was sent there
            Drop(Initial);
        }

        if (payload.IsEmpty)
            throw new QuicException(QuicError.ProtocolViolation, "A packet holds nothing.");
        (_idleSince, _hasAsked) = (now, false);
        bool isEliciting = TakeFrames(at, payload, path, out bool goesOn, now);
        if (goesOn && path != _paths.Here && at == Application && number > space.Largest && _state == State.Open)
        {
            _paths.Follow(path, now, _recovery.Patience);
            Settle(now);
        }

        if (space.IsOver)
            return;
        Note(space, at, number, isEliciting, mark, now);
        if (isEliciting && at != Application)
            _recovery.Hurry(now);
    }

    /// <summary>What is known of the way to the client holds for as long as it is the same, and is known anew after that.</summary>
    private void Settle(long now)
    {
        if (_paths.HasMoved(out bool isElsewhere))
            _recovery.Move(isElsewhere, now);
    }

    /// <summary>Remembers that the packet came, and when the client is to hear of it.</summary>
    private static void Note(Space space, int at, long number, bool isEliciting, Mark mark, long now)
    {
        MarksTold marked = space.Marked;
        space.Marked = mark switch
        {
            Mark.Capable => marked with { Capable = marked.Capable + 1 },
            Mark.Capable1 => marked with { Capable1 = marked.Capable1 + 1 },
            Mark.Congested => marked with { Congested = marked.Congested + 1 },
            _ => marked,
        };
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
        space.AcknowledgeBy = at != Application || !isInOrder || space.ToAcknowledge >= 2 || mark == Mark.Congested ? now : now + AckDelay;
    }

    /// <summary>Gives whether the packet wants to be acknowledged: that is, whether it does anything but that itself.</summary>
    /// <param name="at">Of which row of numbers.</param>
    /// <param name="payload">What it holds.</param>
    /// <param name="path">Where it came from.</param>
    /// <param name="goesOn">Whether the connection goes on from there: it holds more than what finds out whether it could (RFC 9000, 9.1).</param>
    /// <param name="now">The time.</param>
    private bool TakeFrames(int at, ReadOnlySpan<byte> payload, ClientPath path, out bool goesOn, long now)
    {
        bool isEliciting = false;
        goesOn = false;
        var reader = new FrameReader(payload);
        while (!reader.IsAtEnd && _state == State.Open)
        {
            byte type = reader.Type();
            if (type > FrameType.HandshakeDone)
                throw new QuicException(QuicError.FrameEncoding, "A frame is of a type that there is not.");
            if (at != Application && type is not (FrameType.Padding or FrameType.Ping or FrameType.Ack or FrameType.AckWithEcn or FrameType.Crypto or FrameType.Close))
                throw new QuicException(QuicError.ProtocolViolation, "A frame comes before the end of the handshake.");
            isEliciting |= type is not (FrameType.Padding or FrameType.Ack or FrameType.AckWithEcn or FrameType.Close or FrameType.CloseByApplication);
            goesOn |= type is not (FrameType.Padding or FrameType.PathChallenge or FrameType.PathResponse or FrameType.NewConnectionId);
            switch (type)
            {
                case FrameType.Padding:
                    reader.SkipPadding();
                    break;
                case FrameType.Ping:
                    break;
                case FrameType.Ack or FrameType.AckWithEcn:
                    TakeAcknowledgment(at, ref reader, type == FrameType.AckWithEcn, now);
                    break;
                case FrameType.Crypto:
                    TakeCrypto(at, reader.Number(), reader.Take(reader.Number()));
                    if (_spaces[at].IsOver)
                        return false; // the client goes on by other keys, and what else is there is of no use
                    break;
                case FrameType.Close or FrameType.CloseByApplication:
                    if (type == FrameType.Close && !IsAgreed && reader.Number() - (long)QuicError.Crypto is >= 0 and <= byte.MaxValue and var alert)
                        Refusal = TlsRefusal.ByClient((byte)alert);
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
                        Raise(_mayOpen);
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
                    _paths.GiveBack(path, BitConverter.ToUInt64(reader.Take(sizeof(ulong))));
                    break;
                case FrameType.PathResponse:
                    ulong answer = BitConverter.ToUInt64(reader.Take(sizeof(ulong)));
                    if (!_paths.HasAsked)
                        throw new QuicException(QuicError.ProtocolViolation, "The client answers what it was not asked.");
                    if (_paths.Answer(answer, now)) // else it is late
                        Settle(now);
                    break;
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
            _recovery.MostDelay = 1000 * _theirs.MaxAckDelay;
            _recovery.Size.Allow(_theirs.MaxPayload);
        }

        if (!_tls.IsOver)
            return;
        _isAgreed = _tellsAgreed = _keys!.IsConfirmed = true;
        Drop(Handshake); // the client is told that all is well, and needs to hear nothing else of it
        _recovery.LeaveOutSome();
        _tls.Dispose();
        Raise(_mayOpen);
    }

    /// <summary>The client goes on by other keys: these are of no use any more, nor is what was sent by them.</summary>
    private void Drop(int at)
    {
        _spaces[at].Dispose();
        _recovery.Drop(at);
    }

    void IHandshakeCarrier.Send(TlsLevel level, ReadOnlySpan<byte> messages) => _spaces[(int)level].Crypto.Write(messages);

    void IHandshakeCarrier.Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret)
    {
        if (level == TlsLevel.Handshake)
            _spaces[Handshake].Keys = PacketKeys.OfHandshake(_cryptography, clientSecret, serverSecret);
        else
            _keys = new ApplicationKeys(_cryptography, clientSecret, serverSecret);
    }

    // ---- What the client has ---------------------------------------------------------------------------------------

    private void TakeAcknowledgment(int at, ref FrameReader reader, bool hasEcn, long now)
    {
        const long MostDelay = 1 << 24; // before it is multiplied
        long largest = reader.Number(), delay = Math.Min(reader.Number(), MostDelay);
        long count = reader.Number(), start = largest - reader.Number();
        bool isTrue = largest < _recovery.Next(at); // said once the frame is known to be one, for it is wrong in itself otherwise
        if (start < 0)
            throw NoNumber();
        isTrue &= !_recovery.HasLeftOut(at, start, largest);
        if (isTrue)
            _recovery.Take(at, start, largest, largest);
        for (; count > 0; count--)
        {
            long end = start - reader.Number() - 2;
            start = end - reader.Number();
            if (start < 0)
                throw NoNumber();
            isTrue &= !_recovery.HasLeftOut(at, start, end);
            if (isTrue)
                _recovery.Take(at, start, end, largest);
        }

        if (!isTrue)
            throw new QuicException(QuicError.ProtocolViolation, "The client has packets that were not sent.");
        MarksTold? told = hasEcn ? new MarksTold(reader.Number(), reader.Number(), reader.Number()) : null;
        _recovery.EndAcknowledgment(at, largest, at == Application ? delay << _theirs!.AckExponent : 0, now, told); // the others are answered at once
        if (at == Application)
            _keys!.Acknowledge(largest);
    }

    private static QuicException NoNumber() => new(QuicError.FrameEncoding, "The client has packets of a number below 0.");

    void ITeller.Arrive(int at, in Sent told)
    {
        Space space = _spaces[at];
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

    bool ITeller.HasNews(int at) => HasNews(at);

    void ITeller.Lose(int at, in Sent told)
    {
        switch (told.What)
        {
            case Told.Acknowledgment: // the next one tells it too
                break;
            case Told.Crypto:
                _spaces[at].Crypto.Lose(told.Start, told.End);
                break;
            case Told.Room: // if a later word has not said more
                _tellsRoom |= told.Start == _allowed;
                break;
            case Told.Streams:
                _tellsRequests |= told.Start == _requestsAllowed;
                break;
            case Told.OneWayStreams:
                _tellsOthers |= told.Start == _othersAllowed;
                break;
            case Told.HandshakeDone:
                _tellsAgreed = true;
                break;
            case Told.RetiredId:
                _retired.Enqueue(told.Start);
                break;
            default:
                told.Stream!.Lose(told);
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
                Begin(NewStream().Begin((begun << 2) | (isOneWay ? 2L : 0), isOneWay ? _limits.OneWayStreamWindow : _limits.StreamWindow, isOneWay ? -1 : _theirs!.MaxStreamData));
        }

        return _streams.GetValueOrDefault(id);
    }

    private QuicStream NewStream() => _spareStreams.TryPop(out QuicStream? spare) ? spare : new QuicStream(this);

    private void Begin(QuicStream stream)
    {
        _streams.Add(stream.Id, stream);
        _begun.Enqueue(stream);
        Raise(_begins);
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
        Holds(0);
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

    /// <summary>Whether an array of so many bytes may be kept until the client has what lies in it, for its writer to go on.</summary>
    public bool TryKeep(int bytes)
    {
        if (_kept + bytes > MostKept || !Holds(bytes))
            return false;
        _kept += bytes;
        return true;
    }

    /// <summary>So many bytes of the arrays are there no more.</summary>
    public void KeepsNoMore(int bytes)
    {
        _kept -= bytes;
        Holds(0);
    }

    /// <summary>Whether there is memory left for what has come and was not read, on all of the streams together.</summary>
    public bool MayKeep => Holds(0);

    /// <summary>Counts what the connection holds, and so many bytes more. Once it is over it holds nothing.</summary>
    private bool Holds(long more) => _state != State.Open || _share.TryHold(_kept + _came - _consumed + more);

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
        if (!stream.IsOver || !_streams.Remove(stream.Id))
            return;
        bool isOurs = (stream.Id & 1) != 0, isBidirectional = stream.IsBidirectional;
        if (stream.Forget())
            Keep(stream);
        if (isOurs)
            return;
        if (isBidirectional)
        {
            if (++_requestsOver + _limits.Streams - _requestsAllowed < Math.Max(1, _limits.Streams / 4))
                return; // or sooner, with something else
            AllowRequests();
        }
        else
        {
            _othersAllowed = ++_othersOver + _limits.OneWayStreams;
            _tellsOthers = true;
        }
    }

    /// <summary>Nobody knows anything of the stream any more: it may be another.</summary>
    public void Keep(QuicStream stream)
    {
        if (_spareStreams.Count < MostSpare && stream.IsLight)
            _spareStreams.Push(stream);
    }

    private void AllowRequests() => (_requestsAllowed, _tellsRequests) = (_requestsOver + _limits.Streams, true);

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
                    QuicStream stream = NewStream().Begin((_ours++ << 2) | 3, window: 0, _theirs!.MaxOneWayStreamData);
                    _streams.Add(stream.Id, stream);
                    return stream;
                }

                room = _mayOpen.Wait();
            }

            await room.ConfigureAwait(false);
        }
    }

    // ---- What leaves -------------------------------------------------------------------------------------------------

    /// <summary>
    /// What is to happen by now, whatever came. A client that is not there any more is not told that the connection is over; one that is told is waited for, for it to be told
    /// again if it goes on.
    /// </summary>
    private void Look(long now)
    {
        if (_state == State.Open && now >= Math.Min(IdleUntil, _isAgreed ? long.MaxValue : _agreeBy))
        {
            End(0, isApplication: false, "The client has gone.");
            (_state, _isGone) = (State.Drained, true);
        }

        if (_state != State.Open)
        {
            if (_goneAt == long.MaxValue)
                _goneAt = now + Several * _recovery.Patience;
            _isGone |= now >= _goneAt;
            return;
        }

        if (_keys is not { HasToForget: true })
        {
            _forgetAt = long.MaxValue;
        }
        else if (_forgetAt == long.MaxValue)
        {
            _forgetAt = now + Several * _recovery.Patience; // some of what the client sent before may be on its way
        }
        else if (now >= _forgetAt)
        {
            _keys.Forget();
            _forgetAt = long.MaxValue;
        }

        _paths.Look(now);
        _recovery.Look(now, MayAnswer);
    }

    /// <summary>Writes a datagram for the client. Gives its length, or 0: there is nothing to send, or nothing may be sent now.</summary>
    /// <param name="datagram">
    /// Where it goes, in <see cref="LeastDatagram"/> bytes at least. It has <see cref="DatagramSize"/> bytes when it is full; where there is room for more, one that is larger may find out
    /// whether the path takes it.
    /// </param>
    /// <param name="now">The time.</param>
    /// <param name="to">Where it goes: not always where the one before went.</param>
    /// <param name="mark">What it says to routers.</param>
    public int Write(Span<byte> datagram, long now, out IPath? to, out Mark mark)
    {
        lock (Hold)
        {
            to = _paths.Here.Name;
            mark = Mark.None;
            try
            {
                return WriteNext(datagram, now, ref to, ref mark);
            }
            catch (QuicException e) // its keys are worn, whatever it had to say, and nothing can be said by others
            {
                if (_state == State.Open)
                    End((long)e.Error, isApplication: false, e.Message);
                _state = State.Drained;
                return 0;
            }
        }
    }

    private int WriteNext(Span<byte> datagram, long now, ref IPath? to, ref Mark mark)
    {
        Look(now);
        to = _paths.Here.Name;
        _sendAt = long.MaxValue;
        if (_state == State.Drained || _isGone)
            return 0;
        if (_state == State.Open && _isAgreed && _paths.Next(now) is { } path && WriteOfPath(datagram[..LeastDatagram], path, now) is > 0 and int written)
        {
            to = path.Name;
            return written;
        }

        if (!MayAnswer)
            return 0;
        if (_state == State.Closing)
            return WriteEnd(datagram[..LeastDatagram], now);
        bool isPadded = false, isFree = _recovery.Congestion.MaySend(now);
        if (isFree && _paths.IsMeasured && _recovery.Size.Next(datagram.Length, now) is > 0 and int larger && HasStreamToSend())
        {
            if (_recovery.Congestion.HasRoomFor(larger))
                return WriteLarger(datagram[..larger], now);
            isFree = !_recovery.Congestion.MakesRoomFor(larger);
        }

        datagram = datagram[..Math.Min(datagram.Length, _recovery.IsAsking ? LeastDatagram : Full)]; // what asks is to get there, if anything does
        _marks = _recovery.Marks.IsOn;
        mark = _marks ? Mark.Capable : Mark.None;
        int length = 0;
        for (int at = Initial; at <= Application && datagram.Length - length >= LeastPacket; at++)
        {
            if (HasToSend(at, isFree, now))
                length += WritePacket(at, datagram[length..], IsLast(at, isFree, now), isFree, ref isPadded, now);
        }

        _paths.Here.Sent += length;
        _recovery.EndDatagram();
        if (length == datagram.Length && _isAgreed)
            _recovery.Size.Fill();
        if (length == 0)
        {
            bool isHeld = HasNews(Initial) || HasNews(Handshake) || HasNews(Application);
            _recovery.Congestion.IsHeld = isHeld;
            if (isHeld)
                _sendAt = _recovery.Congestion.MaySendAt(now);
        }

        return length;
    }

    private bool IsLast(int at, bool isFree, long now)
    {
        for (int next = at + 1; next <= Application; next++)
        {
            if (HasToSend(next, isFree, now))
                return false;
        }

        return true;
    }

    private bool IsOpen(int at) => !_spaces[at].IsOver && (at == Application ? _isAgreed : _spaces[at].Keys is not null);

    /// <summary>Whether a packet of that row of numbers is to leave now: what came is to be acknowledged, the client is to be asked, or there is news and room for it.</summary>
    private bool HasToSend(int at, bool isFree, long now) => IsOpen(at) && (_spaces[at].AcknowledgeBy <= now || _recovery.HasToProbe(at) || (isFree && HasNews(at)));

    /// <summary>Whether there is something to tell the client, but what came.</summary>
    private bool HasNews(int at) => IsOpen(at) && (_spaces[at].Crypto.HasToSend(long.MaxValue)
        || (at == Application && (_tellsAgreed || _tellsRoom || _tellsRequests || _tellsOthers || _retired.Count > 0 || HasStreamToSend())));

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
    private int WritePacket(int at, Span<byte> room, bool isLast, bool isFree, ref bool isPadded, long now)
    {
        Space space = _spaces[at];
        long number = _recovery.Next(at);
        int numberLength = Math.Max(LeastNumber, PacketNumber.LengthOf(number, _recovery.Heard(at)));
        if (numberLength > PacketNumber.MostBytes)
            return 0; // the client has not said anything for so long that it could not tell this one
        int numberAt = at == Application ? PacketHeader.WriteShort(room, _client, _spins, numberLength)
            : PacketHeader.WriteLong(room, at == Initial ? PacketKind.Initial : PacketKind.Handshake, _client, _name, numberLength);
        int payloadAt = numberAt + numberLength;
        var writer = new FrameWriter(room[payloadAt..^PayloadKey.Tag]);
        if (space.ToAcknowledge > 0 && space.Came.Count > 0)
            WriteAcknowledgment(space, at, ref writer, now);
        int before = writer.Length;
        bool probes = _recovery.HasToProbe(at);
        if (probes && !HasNews(at))
            _recovery.Repeat(at);
        if (probes || isFree)
        {
            WriteCrypto(space, at, ref writer);
            if (at == Application)
                WriteRest(ref writer);
            if (writer.Length == before && (probes || _silent >= MostSilent)) // what the client never hears of would be kept for ever
                writer.Byte(FrameType.Ping);
        }

        bool isEliciting = writer.Length > before;
        _silent = isEliciting ? 0 : _silent + 1;
        if (isEliciting && !_hasAsked)
            (_idleSince, _hasAsked) = (now, true);

        // A client drops an Initial that comes in less (14.1); and what is hidden by itself has to be long enough
        isPadded |= at == Initial && isEliciting;
        int length = Math.Max(payloadAt + writer.Length, numberAt + PacketNumber.MostBytes) + PayloadKey.Tag;
        if (isPadded && (isLast || room.Length - length < LeastPacket))
            length = room.Length;
        else if (at == Application && length < room.Length && room.Length - length < LeastPacket && HasStreamToSend())
            length = room.Length; // what had no room left here is in the next one, and those of one size leave together
        Span<byte> packet = room[..length];
        packet[(payloadAt + writer.Length)..^PayloadKey.Tag].Clear();
        if (at == Application)
            _keys!.Seal(packet, numberAt, numberLength, number);
        else
            space.Keys!.Seal(packet, numberAt, numberLength, number);
        _recovery.Send(at, length, isEliciting, now, _marks);
        return length;
    }

    /// <summary>
    /// What finds out whether the client is somewhere, in a datagram of its own: a whole one, unless that is more than may go there (8.2.1). Nobody misses it, for it is not told
    /// again, and what the connection may have on its way is not reckoned by what goes elsewhere.
    /// </summary>
    private int WriteOfPath(Span<byte> datagram, ClientPath path, long now)
    {
        long number = _recovery.Next(Application);
        int numberLength = Math.Max(LeastNumber, PacketNumber.LengthOf(number, _recovery.Heard(Application)));
        if (numberLength > PacketNumber.MostBytes)
            return 0;
        Span<byte> packet = datagram[..(int)Math.Min(datagram.Length, path.Room)];
        int numberAt = PacketHeader.WriteShort(packet, _client, _spins, numberLength);
        Span<byte> payload = packet[(numberAt + numberLength)..^PayloadKey.Tag];
        var writer = new FrameWriter(payload);
        path.Write(ref writer, isWhole: packet.Length == LeastDatagram, now);
        payload[writer.Length..].Clear();
        _keys!.Seal(packet, numberAt, numberLength, number);
        _recovery.Send(Application, packet.Length, isEliciting: false, now);
        path.Sent += packet.Length;
        return packet.Length;
    }

    /// <summary>
    /// A datagram that is larger than those that the path is known to take, and holds nothing: if the client says that it has it, those that follow are as large. It leaves before others do, so that it is known soon
    /// whether it was lost.
    /// </summary>
    private int WriteLarger(Span<byte> packet, long now)
    {
        long number = _recovery.Next(Application);
        int numberLength = Math.Max(LeastNumber, PacketNumber.LengthOf(number, _recovery.Heard(Application)));
        if (numberLength > PacketNumber.MostBytes)
            return 0;
        int numberAt = PacketHeader.WriteShort(packet, _client, _spins, numberLength);
        Span<byte> payload = packet[(numberAt + numberLength)..^PayloadKey.Tag];
        payload.Clear();
        payload[0] = FrameType.Ping;
        _keys!.Seal(packet, numberAt, numberLength, number);
        _recovery.Try(packet.Length, now);
        _paths.Here.Sent += packet.Length;
        return packet.Length;
    }

    /// <summary>The packets that came, from the last one on (RFC 9000, 19.3).</summary>
    private void WriteAcknowledgment(Space space, int at, ref FrameWriter writer, long now)
    {
        const int Exponent = 3; // of the delay: what a client expects unless it is told otherwise
        bool isMarked = space.Marked != default;
        writer.Byte(isMarked ? FrameType.AckWithEcn : FrameType.Ack);
        long largest = space.Came[space.Came.Count - 1].End - 1;
        writer.Number(largest);
        writer.Number(at == Application ? Math.Max(0, now - space.LargestAt) >> Exponent : 0);
        int last = space.Came.Count - 1, count = Math.Min(last, (writer.Left - FrameWriter.MostOf(5)) / FrameWriter.MostOf(2) / 2); // and room for something else
        writer.Number(count);
        writer.Number(space.Came[last].End - 1 - space.Came[last].Start);
        for (int i = last - 1; i >= last - count; i--)
        {
            writer.Number(space.Came[i + 1].Start - space.Came[i].End - 1);
            writer.Number(space.Came[i].End - 1 - space.Came[i].Start);
        }

        if (isMarked)
        {
            writer.Number(space.Marked.Capable);
            writer.Number(space.Marked.Capable1);
            writer.Number(space.Marked.Congested);
        }

        _recovery.Add(at, new Sent(Told.Acknowledgment, Start: largest));
        (space.ToAcknowledge, space.AcknowledgeBy) = (0, long.MaxValue);
    }

    private void WriteCrypto(Space space, int at, ref FrameWriter writer)
    {
        const int LengthSize = 2;
        int header = 1 + FrameWriter.SizeOf(space.Crypto.Written) + LengthSize;
        while (space.Crypto.HasToSend(long.MaxValue) && writer.Left > FrameWriter.MostOf(2))
        {
            (long offset, int length) = space.Crypto.Next(writer.Left - header, long.MaxValue);
            writer.Byte(FrameType.Crypto);
            writer.Number(offset);
            writer.Short(length);
            space.Crypto.WriteTo(ref writer, offset, length);
            _recovery.Add(at, new Sent(Told.Crypto, Start: offset, End: offset + length));
        }
    }

    /// <summary>What only an open connection has to say: of itself first, then of its streams.</summary>
    private void WriteRest(ref FrameWriter writer)
    {
        int start = writer.Length;
        Tell(ref writer, ref _tellsAgreed, FrameType.HandshakeDone, Told.HandshakeDone, -1);
        Tell(ref writer, ref _tellsRoom, FrameType.MaxData, Told.Room, _allowed);
        Tell(ref writer, ref _tellsRequests, FrameType.MaxStreams, Told.Streams, _requestsAllowed);
        Tell(ref writer, ref _tellsOthers, FrameType.MaxOneWayStreams, Told.OneWayStreams, _othersAllowed);
        while (_retired.Count > 0 && writer.Left > FrameWriter.MostOf(1))
        {
            long retired = _retired.Dequeue();
            writer.Byte(FrameType.RetireConnectionId);
            writer.Number(retired);
            _recovery.Add(Application, new Sent(Told.RetiredId, Start: retired));
        }

        // The first in turn fills the packet; when it has more, the next packet is another's
        while (writer.Left > FrameWriter.MostOf(3) && HasStreamToSend())
        {
            QuicStream stream = _toSend.Dequeue();
            stream.IsQueued = false;
            int before = writer.Length;
            stream.Write(ref writer, _recovery);
            Queue(stream);
            if (writer.Length == before)
                break;
        }

        // A client that waits for room would begin all those that it is told of at once, and lose some before a narrow place: it is told of the few that are over by now
        if (writer.Length == start || writer.Left < FrameWriter.MostOf(1) || _requestsOver + _limits.Streams == _requestsAllowed)
            return;
        AllowRequests();
        Tell(ref writer, ref _tellsRequests, FrameType.MaxStreams, Told.Streams, _requestsAllowed);
    }

    private void Tell(ref FrameWriter writer, ref bool tells, byte type, Told what, long value)
    {
        if (!tells || writer.Left < FrameWriter.MostOf(1))
            return;
        writer.Byte(type);
        if (value >= 0)
            writer.Number(value);
        _recovery.Add(Application, new Sent(what, Start: value));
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
        _share.TryHold(0);
        _streams.Clear();
        _toSend.Clear();
        _begun.Clear();
        Raise(_begins);
        Raise(_mayOpen);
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
            if (!IsOpen(at))
                continue;
            Span<byte> room = datagram[length..];
            int numberLength = PacketNumber.MostBytes;
            int numberAt = at == Application ? PacketHeader.WriteShort(room, _client, _spins, numberLength)
                : PacketHeader.WriteLong(room, at == Initial ? PacketKind.Initial : PacketKind.Handshake, _client, _name, numberLength);
            var writer = new FrameWriter(room[(numberAt + numberLength)..^PayloadKey.Tag]);
            WriteEnd(ref writer, at);
            Span<byte> packet = room[..(numberAt + numberLength + writer.Length + PayloadKey.Tag)];
            if (at == Application)
                _keys!.Seal(packet, numberAt, numberLength, _recovery.Next(at));
            else
                space.Keys!.Seal(packet, numberAt, numberLength, _recovery.Next(at));
            _recovery.Send(at, packet.Length, isEliciting: false, now);
            length += packet.Length;
        }

        _paths.Here.Sent += length;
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
            (_state, _isGone) = (State.Drained, true);
            foreach (Space space in _spaces)
                space.Dispose();
            _keys?.Dispose();
            _tls.Dispose();
        }
    }
}
