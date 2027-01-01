using System.Security.Cryptography;

namespace Evariops.Http.Quic;

/// <summary>Who has told the client something, and is to know what became of it.</summary>
internal interface ITeller
{
    /// <summary>The client has it.</summary>
    void Arrive(int space, in Sent told);

    /// <summary>It is to be told again, unless something else has made it useless.</summary>
    void Lose(int space, in Sent told);

    /// <summary>Whether it has more to say there, that may be waiting for room.</summary>
    bool HasNews(int space);
}

/// <summary>
/// The packets that are on their way to the client, of the three rows of numbers, and what becomes of them (RFC 9002): one that it does not have though it has later ones is
/// lost, and when it says nothing at all it is asked, less and less often.
/// </summary>
internal sealed class Recovery(ITeller teller, bool canMark = false)
{
    private const int MostReordered = 3;       // packets that overtake one before it is lost
    private const int MostProbes = 2;          // datagrams at a time
    private const int MostHurried = 3;         // times that something is told again before its time: it may be on its way
    private const int LeastSince = 20_000;     // microseconds since it was told: before that, what the client asks has crossed it
    private const int MostDoublings = 16;      // of its patience: it will have ended long before
    private const int Persistent = 3;          // times its patience, without anything that came: the path is another
    private const int LeastApart = 64, MostApart = 320; // packets from what the client has said to the next number that is left out

    private sealed class Space
    {
        public readonly SentPackets Sent = new();
        public long Heard = PacketNumber.None; // the largest that the client has
        public long LostAt = long.MaxValue;    // when the next of those before it is lost
        public bool IsAsked;                   // by those that are to be sent now
        public long RepeatFrom, RepeatUntil;   // what they say again
    }

    private readonly Space[] _spaces = [new(), new(), new()];
    private readonly List<(int Size, long SentAt)> _arrived = []; // by the acknowledgment that is being read
    private bool _isLargestNew;
    private int _arrivedMarked;
    private long _largestSentAt;
    private int _doublings, _probes, _hurried;
    private long _askedAt = long.MinValue;     // when the client was last asked, of whatever row
    private long _leftOut = PacketNumber.None, _leavesOutAt = long.MaxValue; // the number that no packet of the last row has, and the next

    public RoundTrip Path { get; private set; } = new();

    public Congestion Congestion
    {
        get => field ??= new Congestion(Path);
        private set;
    }

    /// <summary>How large the datagrams are that the path takes, once the handshake is over.</summary>
    public PathSize Size { get; } = new();

    /// <summary>Whether routers may say that they fill up, in the place of dropping packets.</summary>
    public Marks Marks { get; } = new(canMark);

    /// <summary>How long the client may wait before it says what it has, once the handshake is over.</summary>
    public long MostDelay { get; set; } = 25_000;

    /// <summary>After how long the client is asked whether it is there, when it has said something lately. What is to last for a while is told in these.</summary>
    public long Patience => Path.Patience + MostDelay;

    // ---- What leaves ------------------------------------------------------------------------------------------------

    /// <summary>The number of the next packet, and the largest that the client has.</summary>
    public long Next(int space) => _spaces[space].Sent.Next;

    public long Heard(int space) => _spaces[space].Heard;

    /// <summary>The packet that is being made tells this.</summary>
    public void Add(int space, in Sent told) => _spaces[space].Sent.Add(told);

    /// <summary>That packet leaves.</summary>
    /// <param name="space">Of which row.</param>
    /// <param name="size">Its bytes.</param>
    /// <param name="isEliciting">Whether it does anything but to acknowledge others: if not, nobody misses it.</param>
    /// <param name="now">The time.</param>
    /// <param name="isMarked">Whether its datagram says that routers may mark it.</param>
    public void Send(int space, int size, bool isEliciting, long now, bool isMarked = false)
    {
        SentPackets sent = _spaces[space].Sent;
        sent.Close(now, size, isEliciting, isMarked);
        if (space == _spaces.Length - 1 && sent.Next >= _leavesOutAt)
        {
            (_leftOut, _leavesOutAt) = (sent.Next, long.MaxValue);
            sent.LeaveOut();
        }

        if (isMarked)
            Marks.Send(space);
        if (isEliciting)
            Congestion.Send(size, now);
    }

    /// <summary>The same, of one that holds nothing: it finds out whether the path takes one of its size.</summary>
    public void Try(int size, long now)
    {
        Size.Ask(_spaces[^1].Sent.Next);
        Send(_spaces.Length - 1, size, isEliciting: true, now);
    }

    /// <summary>
    /// From now on, a number of the last row is given to no packet now and then, and nobody can tell which. A client that says that it has what it never got would be sent more than the path takes: it
    /// gives itself away by saying so of that one (RFC 9000, 21.4). There is one at a time, and another once the client has said something of those behind it.
    /// </summary>
    public void LeaveOutSome() => _leavesOutAt = _spaces[^1].Sent.Next + RandomNumberGenerator.GetInt32(LeastApart, MostApart);

    /// <summary>Whether one that was left out is among these: who has them has what was not sent.</summary>
    public bool HasLeftOut(int space, long start, long last) => space == _spaces.Length - 1 && _leftOut >= start && _leftOut <= last;

    /// <summary>Whether a packet is to leave whatever else holds: the client is asked whether it is there.</summary>
    public bool HasToProbe(int space) => _probes > 0 && _spaces[space].IsAsked;

    /// <summary>Whether the next datagrams ask the client whether it is there.</summary>
    public bool IsAsking => _probes > 0;

    /// <summary>A datagram has all that it holds.</summary>
    public void EndDatagram() => _probes = Math.Max(0, _probes - 1);

    /// <summary>Has the oldest packet that nothing is known of told again, for a probe to be of some use. The packet may still come.</summary>
    public void Repeat(int space)
    {
        Space of = _spaces[space];
        for (long number = Math.Max(of.Sent.First, of.RepeatFrom); number < of.RepeatUntil; number++)
        {
            if (!of.Sent.TryGet(number, out SentPacket packet) || !packet.IsEliciting)
                continue;
            of.RepeatFrom = number + 1;
            Lose(space, packet);
            return;
        }
    }

    private void Lose(int space, in SentPacket packet)
    {
        for (long told = packet.First; told < packet.First + packet.Count; told++)
            teller.Lose(space, _spaces[space].Sent[told]);
    }

    /// <summary>No packet of this row is of any use to the client any more: its keys are gone (6.4).</summary>
    public void Drop(int space)
    {
        Congestion.Land(_spaces[space].Sent.Flying);
        _spaces[space].Sent.Clear();
        (_spaces[space].LostAt, _spaces[space].IsAsked) = (long.MaxValue, false);
        _doublings = 0;
    }

    /// <summary>The connection goes on by another way (RFC 9000, 9.4).</summary>
    /// <param name="isElsewhere">Whether nothing that is known holds there. What was on its way is told again, for it went where the client is no more.</param>
    /// <param name="now">The time.</param>
    public void Move(bool isElsewhere, long now)
    {
        if (isElsewhere)
        {
            Space space = _spaces[^1];
            for (long number = space.Sent.First; number < space.Sent.Next; number++)
            {
                if (space.Sent.TryGet(number, out SentPacket packet) && packet.IsEliciting)
                    Lose(_spaces.Length - 1, packet);
            }

            space.Sent.Clear();
            space.LostAt = long.MaxValue;
            Path = new RoundTrip();
            Congestion = new Congestion(Path);
            Size.Restart();
        }

        Marks.Restart();
        _doublings = 0;
        Ask(now);
    }

    // ---- What the client says that it has ------------------------------------------------------------------------------

    /// <summary>It has the packets from this one to that one. Any number of these make an acknowledgment, that <see cref="EndAcknowledgment"/> ends.</summary>
    public void Take(int space, long start, long last, long largest)
    {
        SentPackets sent = _spaces[space].Sent;
        for (long number = Math.Max(start, sent.First); number <= last; number++)
        {
            if (!sent.TryGet(number, out SentPacket packet))
                continue;
            sent.Remove(number);
            if (number == largest)
                (_isLargestNew, _largestSentAt) = (true, packet.Time);
            _arrivedMarked += packet.IsMarked ? 1 : 0;
            if (packet.Size > QuicLink.LeastDatagram && Size.Arrive(number))
                Congestion.Resize(Size.Value);
            if (packet.IsEliciting)
                _arrived.Add((packet.Size, packet.Time));
            for (long told = packet.First; told < packet.First + packet.Count; told++)
                teller.Arrive(space, sent[told]);
        }
    }

    /// <summary>All of an acknowledgment was read.</summary>
    /// <param name="space">Of which row.</param>
    /// <param name="largest">The largest number in it.</param>
    /// <param name="delay">How long the client says that it kept it.</param>
    /// <param name="now">The time.</param>
    /// <param name="told">What it tells of their marks, if it does.</param>
    public void EndAcknowledgment(int space, long largest, long delay, long now, MarksTold? told = null)
    {
        Space of = _spaces[space];
        bool isCongested = largest > of.Heard && Marks.Take(space, _arrivedMarked, told); // one that comes late tells of a time that is over
        of.Heard = Math.Max(of.Heard, largest);
        if (_leftOut != PacketNumber.None && _leavesOutAt == long.MaxValue && _spaces[^1].Heard > _leftOut)
            LeaveOutSome();
        if (_isLargestNew && _arrived.Count > 0)
        {
            Path.Take(now - _largestSentAt, Math.Min(delay, MostDelay), now);
            Congestion.Time(_largestSentAt, now);
        }

        if (_isLargestNew || _arrived.Count > 0)
            _doublings = 0;
        FindLost(space, now);
        foreach ((int size, long sentAt) in _arrived)
        {
            Congestion.Land(size);
            Congestion.Arrive(size, sentAt, now);
        }

        if (isCongested && _isLargestNew)
            Congestion.Lose(_largestSentAt, now); // as if some had not come (RFC 9002, 7.1): they would not have, for long
        _arrived.Clear();
        (_isLargestNew, _arrivedMarked) = (false, 0);
    }

    /// <summary>Those that the client does not have, and has later ones: enough of them, or for long enough (6.1).</summary>
    private void FindLost(int space, long now)
    {
        Space of = _spaces[space];
        SentPackets sent = of.Sent;
        of.LostAt = long.MaxValue;
        long lostAfter = Path.LostAfter, last = -1, first = -1, leftOut = HasLeftOut(space, 0, of.Heard) ? _leftOut : PacketNumber.None;
        long lastLarge = -1;
        bool isPersistent = false;
        for (long number = sent.First; number < of.Heard; number++)
        {
            if (!sent.TryGet(number, out SentPacket packet))
            {
                first = number == leftOut ? first : -1; // it came
                continue;
            }

            if (packet.Time > now - lostAfter && of.Heard - (number < leftOut ? 1 : 0) < number + MostReordered)
            {
                of.LostAt = Math.Min(of.LostAt, packet.Time + lostAfter);
                continue;
            }

            sent.Remove(number);
            if (!packet.IsEliciting)
                continue;
            Congestion.Land(packet.Size);
            if (packet.Size > QuicLink.LeastDatagram)
            {
                if (number == Size.Asked)
                {
                    Size.Lose();
                    continue;
                }

                lastLarge = packet.Time;
            }

            Lose(space, packet);
            last = packet.Time;
            if (packet.Time <= Path.KnownSince)
                continue;
            first = first < 0 ? packet.Time : first;
            isPersistent |= last - first > Persistent * Patience;
        }

        sent.Trim();
        if (last < 0)
            return;
        if (lastLarge >= 0)
            Doubt(lastLarge, now);
        Congestion.Lose(last, now);
        if (!isPersistent)
            return;
        Congestion.Restart(now);
        Path.Doubt();
    }

    /// <summary>Large datagrams may not get there any more, though the client does hear of the small ones.</summary>
    private void Doubt(long sentAt, long now)
    {
        if (Size.Doubt(sentAt, now))
            Congestion.Resize(Size.Value);
    }

    // ---- What the time brings --------------------------------------------------------------------------------------------

    /// <summary>When <see cref="Look"/> has something to do, if nothing comes until then.</summary>
    /// <param name="maySend">Whether anything may be sent to the client at all: else it is not asked.</param>
    public long LookAt(bool maySend)
    {
        long lost = Math.Min(_spaces[0].LostAt, Math.Min(_spaces[1].LostAt, _spaces[2].LostAt));
        return lost != long.MaxValue || !maySend ? lost : AskAt();
    }

    private long AskAt()
    {
        long at = long.MaxValue;
        for (int space = 0; space < _spaces.Length; space++)
        {
            if (_spaces[space].Sent.Flying > 0)
                at = Math.Min(at, Math.Max(_spaces[space].Sent.LastEliciting, _askedAt) + ((Path.Patience + (space == _spaces.Length - 1 ? MostDelay : 0)) << _doublings));
        }

        return at;
    }

    public void Look(long now, bool maySend)
    {
        if (LookAt(maySend) > now)
            return;
        bool wereLost = false;
        for (int space = 0; space < _spaces.Length; space++)
        {
            if (_spaces[space].LostAt > now)
                continue;
            FindLost(space, now);
            wereLost = true;
        }

        if (wereLost)
            return;
        Marks.Doubt(isAgain: _doublings > 0);
        if (Congestion.Flying >= Size.Value)
            Doubt(_spaces[^1].Sent.LastEliciting, now);
        _doublings = Math.Min(_doublings + 1, MostDoublings);
        Ask(now);
    }

    /// <summary>
    /// The client says something again during the handshake, or asks whether anybody is there: it lacks some of what it was told. It is told again at once, where it would take a
    /// second, for nothing is known of the path yet (RFC 9002, 6.2.3).
    /// </summary>
    public void Hurry(long now)
    {
        SentPackets hellos = _spaces[0].Sent, rest = _spaces[1].Sent;
        if (_hurried >= MostHurried || hellos.Flying + rest.Flying == 0 || now - Math.Max(hellos.LastEliciting, rest.LastEliciting) < LeastSince)
            return;
        Marks.Doubt(isAgain: _hurried++ > 0);
        Ask(now);
    }

    /// <summary>The next datagrams leave whatever else holds, and tell again what the client may lack.</summary>
    private void Ask(long now)
    {
        (_probes, _askedAt) = (MostProbes, now);
        for (int at = 0; at < _spaces.Length; at++)
        {
            // Not only where something is on its way: what was lost may wait for room, that what the client cannot read without it takes
            Space space = _spaces[at];
            (space.IsAsked, space.RepeatFrom, space.RepeatUntil) = (space.Sent.Flying > 0 || teller.HasNews(at), 0, space.Sent.Next);
        }
    }
}
