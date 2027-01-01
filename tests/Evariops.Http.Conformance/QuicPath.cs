using Evariops.Http.Quic;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>Where a client is, or whoever says that he is the client.</summary>
internal sealed record Place(string Host, int Port) : IPath
{
    public bool IsSame(IPath other) => Equals(other);

    public bool IsSameHost(IPath other) => ((Place)other).Host == Host;
}

/// <summary>
/// The path between a client and the server, that takes time, loses some of what it carries, and carries only so much of it. Its time is made up: what a connection does over
/// it is the same each time, however busy the machine is. The client sends again what the server does not acknowledge, after a while. It may be given another address on the way,
/// at any time and without being told: what still goes to the one before is lost. Wherever the server is not sure that the client is, it is to send three times what came from
/// there at the most (RFC 9000, 8), and that is looked at with each datagram.
/// </summary>
internal sealed class QuicPath(QuicClient client, int seed)
{
    private const int AckDelay = 5_000, MostOfAcknowledgment = 200;
    private static readonly Place s_thief = new("z", 1);

    private readonly Random _random = new(seed);
    private readonly PriorityQueue<(bool ToServer, byte[] Datagram, IPath? Place, Mark Mark, byte[]? Answer), (long At, long Order)> _carried = new();
    private readonly Dictionary<(int Space, long Number), (byte[] Payload, long SentAt)> _unheard = [];
    private long _order;
    private double _freeAt;
    private const long Long = 1_000_000;
    private long _waitedAt = -1;
    private int _heard, _toAcknowledge;
    private long _acknowledgeBy = long.MaxValue, _askBy = long.MaxValue, _lookAt, _until = long.MaxValue, _moveAt = long.MaxValue, _heardAt;
    private readonly Dictionary<IPath, (long Came, long Sent, bool IsSure)> _places = [];
    private readonly Dictionary<string, IPath> _asked = []; // where each value has gone that the client is to give back
    private int _ports = 1;
    private bool _isUnmarked;

    /// <summary>One way, in microseconds, and how much more it may take.</summary>
    public int Delay { get; init; } = 10_000;

    public int Jitter { get; init; }

    /// <summary>The part of the datagrams that is lost, whatever their number; and of those of the client that come twice.</summary>
    public double Lost { get; init; }

    public double Doubled { get; init; }

    /// <summary>What it carries to the client in a microsecond, and the bytes that may wait for that. The others are lost.</summary>
    public double Rate { get; init; } = double.PositiveInfinity;

    public int Queue { get; init; } = int.MaxValue;

    private static readonly Action s_nobody = static () => { };

    /// <summary>Called when something of a stream has come to the server: who serves it goes on by itself, and is to be waited for before the time goes on.</summary>
    public Action Served { get; init; } = s_nobody;

    /// <summary>How long the client keeps an address in the mean, in microseconds, or 0: as long as it lives.</summary>
    public int Stays { get; init; }

    /// <summary>The part of the datagrams of the client that somebody else sends too, from where he is, and before they come from the client.</summary>
    public double Stolen { get; init; }

    /// <summary>What part of the datagrams that may be marked is, on either way; and of the addresses, behind which the marks are lost.</summary>
    public double Congested { get; init; }

    public double Unmarked { get; init; }

    public int Moves { get; private set; }

    public int Carried { get; private set; }

    public int Dropped { get; private set; }

    /// <summary>The datagrams that were more than it carries, and the largest that was sent.</summary>
    public int TooLarge { get; private set; }

    public int Largest { get; set; }

    private int Space => client.Keys is not null ? Application : client.Numbers[Handshake].Count > 0 ? Handshake : Initial;

    // ---- What the client does -----------------------------------------------------------------------------------------

    /// <summary>Sends a packet, and again as long as the server does not say that it has it.</summary>
    public void Send(int space, byte[] payload)
    {
        _askBy = space == Application ? long.MaxValue : client.Now + Patience;
        _unheard.Add((space, client.Next(space)), (payload, client.Now));
        Carry(toServer: true, client.Packet(space, payload, length: space == Initial ? 1200 : 0));
    }

    /// <summary>The bytes of a stream, all at once.</summary>
    public void SendStream(long id, byte[] bytes)
    {
        const int Piece = 1100;
        for (int at = 0; at < bytes.Length; at += Piece)
            Send(Application, QuicClient.Stream(id, at, bytes[at..Math.Min(bytes.Length, at + Piece)], isLast: at + Piece >= bytes.Length));
    }

    /// <summary>The handshake, both ends of it.</summary>
    public void Connect(long most = 10_000_000)
    {
        byte[] hello = client.Tls.SayHello()[5..];
        for (int at = 0; at < hello.Length; at += 1000)
            Send(Initial, Crypto(at, hello[at..Math.Min(hello.Length, at + 1000)]));
        Run(() => client.Keys is not null, most);
        Send(Handshake, Crypto(0, client.Tls.FinishMessage));
        client.Tls.Finish();
        Run(() => client.Heard.Any(static h => h.Type == FrameType.HandshakeDone), most);
        if (Stays > 0)
            _moveAt = client.Now + Stay();
    }

    private long Stay() => 1 + (long)(-Math.Log(1 - _random.NextDouble()) * Stays);

    /// <summary>The client has another address from now on: most often another port alone, and sometimes one that it had before.</summary>
    private void Move()
    {
        var at = (Place)client.At!;
        IPath[] before = [.. _places.Keys.Where(p => !p.Equals(at) && !p.Equals(s_thief))];
        client.At = _random.Next(4) switch
        {
            0 => new Place(at.Host + "+", at.Port),
            1 when before.Length > 0 => before[_random.Next(before.Length)],
            _ => new Place(at.Host, ++_ports),
        };
        _isUnmarked = _random.NextDouble() < Unmarked;
        Moves++;
        _moveAt = client.Now + Stay();
    }

    private void Hear()
    {
        for (; _heard < client.Heard.Count; _heard++)
        {
            Heard one = client.Heard[_heard];
            _heardAt = client.Now;
            if (one.Type == FrameType.PathChallenge)
            {
                _asked[Convert.ToHexString(one.Bytes)] = client.At!;
                Carry(toServer: true, client.Packet(Application, [FrameType.PathResponse, .. one.Bytes], length: 1200), answer: one.Bytes);
            }

            if (one.Type is not (FrameType.Ack or FrameType.AckWithEcn))
            {
                _toAcknowledge++;
                _acknowledgeBy = _toAcknowledge >= 2 || one.Space != Application ? client.Now : Math.Min(_acknowledgeBy, client.Now + AckDelay);
                if (one.Space != Initial || one.Type == FrameType.HandshakeDone) // the server has no use for what went before
                    Forget(one.Type == FrameType.HandshakeDone ? Handshake : Initial);
                continue;
            }

            long last = one.Numbers[0], first = last - one.Numbers[3];
            for (int i = 4; ; i += 2)
            {
                for (long number = first; number <= last; number++)
                    _unheard.Remove((one.Space, number));
                if (i >= one.Numbers.Length)
                    break;
                last = first - one.Numbers[i] - 2;
                first = last - one.Numbers[i + 1];
            }
        }
    }

    private void Forget(int space)
    {
        if (space == Handshake)
            _askBy = long.MaxValue;
        foreach ((int, long) key in _unheard.Keys.Where(k => k.Space <= space).ToArray())
            _unheard.Remove(key);
    }

    // ---- What goes on ------------------------------------------------------------------------------------------------

    /// <summary>Goes on for so long.</summary>
    public void Wait(long time)
    {
        _until = client.Now + time;
        Run(() => client.Now >= _until);
        _until = long.MaxValue;
    }

    /// <summary>Goes on until this is so.</summary>
    public void Run(Func<bool> isOver, long most = 60_000_000)
    {
        long until = client.Now + most;
        for (int i = 0; ; i++)
        {
            Look();
            if (isOver())
                return;
            long next = Math.Min(Math.Min(Math.Min(_lookAt, _until), Math.Min(_acknowledgeBy, _askBy)), Math.Min(_moveAt, SpeaksAt));
            if (_unheard.Count > 0)
                next = Math.Min(next, _unheard.Values.Min(static u => u.SentAt) + Patience);
            bool isCarried = _carried.TryPeek(out _, out (long At, long Order) first) && first.At <= next;
            if (!isCarried && next - client.Now >= Long && _waitedAt != client.Now && Served != s_nobody)
            {
                // Nothing is on its way, and nobody has anything to do for so long. Or a thread that has, on a machine that is busy, was not given a processor yet
                _waitedAt = client.Now;
                for (int tries = 0; tries < 50 && _carried.Count == 0 && client.Link.LookAt == _lookAt; tries++)
                {
                    Thread.Sleep(10);
                    Look();
                }

                continue;
            }

            client.Now = Math.Max(client.Now, isCarried ? first.At : next);
            Assert.True(client.Now <= until, "It does not come.");
            Assert.False(client.Link.IsGone);
            if (!isCarried)
                continue;
            (bool toServer, byte[] datagram, IPath? place, Mark mark, byte[]? answer) = _carried.Dequeue();
            if (!toServer)
            {
                if (Equals(place, client.At)) // or it goes where the client is no more
                    client.Take(datagram, mark);
                continue;
            }

            int length = datagram.Length;
            if (place is not null)
            {
                (long came, long sent, bool isSure) = _places.GetValueOrDefault(place);
                _places[place] = (came + length, sent, isSure || (_moveAt == long.MaxValue && Space != Initial)); // 8.1: who has the keys of the handshake has heard the server
                if (answer is not null)
                {
                    IPath asked = _asked[Convert.ToHexString(answer)]; // whose address that is, wherever the answer comes from (8.2.3)
                    _places[asked] = _places[asked] with { IsSure = true };
                }
            }

            client.Receive(datagram, client.Now, place, mark);
            if (length > MostOfAcknowledgment && client.Link.IsAgreed)
                Served();
        }
    }

    private long Patience => 3 * (2 * Delay + Jitter) + 30_000;

    /// <summary>Each end sends what it has to by now.</summary>
    private void Look()
    {
        Hear();
        if (_moveAt <= client.Now)
            Move();
        if (_acknowledgeBy <= client.Now)
        {
            for (int space = Initial; space <= Space; space++)
            {
                if (client.Numbers[space].Count > 0)
                    Carry(toServer: true, client.Packet(space, client.Acknowledgment(space), length: space == Initial ? 1200 : 0));
            }

            (_toAcknowledge, _acknowledgeBy) = (0, long.MaxValue);
        }

        foreach (((int space, long number), (byte[] payload, long sentAt)) in _unheard.Where(u => u.Value.SentAt + Patience <= client.Now).ToArray())
        {
            _unheard.Remove((space, number));
            Send(space, payload);
        }

        if (_askBy <= client.Now) // the server may wait to hear more of it before it sends any more (RFC 9002, 6.2.2.1)
            Send(Space, [FrameType.Ping]);
        if (SpeaksAt <= client.Now) // it may be elsewhere, for all that it knows
        {
            _heardAt = client.Now;
            Send(Application, [FrameType.Ping]);
        }

        byte[] room = client.Room;
        for (int length; (length = client.Write(room, client.Now, out IPath? to, out Mark mark)) > 0;)
        {
            Went(to, room.AsSpan(0, length));
            Carry(toServer: false, room[..length], to, mark);
        }

        _lookAt = client.Link.LookAt;
        Assert.True(_lookAt > client.Now); // or it would be asked for ever
    }

    /// <summary>When a client that hears nothing says something, for it may be elsewhere than where the server sends.</summary>
    private long SpeaksAt => _moveAt == long.MaxValue ? long.MaxValue : _heardAt + Patience;

    private void Went(IPath? to, ReadOnlySpan<byte> datagram)
    {
        if (to is null)
            return;
        (long came, long sent, bool isSure) = _places[to]; // nothing goes where nothing came from
        Assert.True(isSure || sent + datagram.Length <= 3 * came, $"{sent + datagram.Length} bytes went to {to}, and {came} came from there.");
        _places[to] = (came, sent + datagram.Length, isSure);
    }

    private void Carry(bool toServer, byte[] datagram, IPath? to = null, Mark mark = Mark.None, byte[]? answer = null)
    {
        if (_random.NextDouble() < Lost)
            return;
        if (toServer)
            (to, mark) = (client.At, Congested > 0 ? Mark.Capable : Mark.None);
        if (_isUnmarked)
            mark = Mark.None;
        else if (mark != Mark.None && _random.NextDouble() < Congested)
            mark = Mark.Congested;
        long at = client.Now + Delay + (Jitter > 0 ? _random.Next(Jitter) : 0);
        if (!toServer)
        {
            Largest = Math.Max(Largest, datagram.Length);
            if (datagram.Length > client.Carries)
            {
                TooLarge++;
                return;
            }

            Carried++;
            double leaves = Math.Max(_freeAt, client.Now);
            if ((leaves - client.Now) * Rate > Queue)
            {
                Dropped++;
                return;
            }

            if (Rate < double.PositiveInfinity)
                _freeAt = leaves + datagram.Length / Rate;
            at += (long)Math.Ceiling(Math.Max(_freeAt, client.Now)) - client.Now;
        }

        if (toServer && _moveAt != long.MaxValue && _random.NextDouble() < Stolen)
            _carried.Enqueue((true, [.. datagram], s_thief, mark, answer), (at - 1, _order++));
        _carried.Enqueue((toServer, datagram, to, mark, answer), (at, _order++));
        if (toServer && _random.NextDouble() < Doubled)
            _carried.Enqueue((true, [.. datagram], to, mark, answer), (at + Delay, _order++));
    }
}
