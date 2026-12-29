using Evariops.Http.Quic;
using static Evariops.Http.Conformance.QuicClient;

namespace Evariops.Http.Conformance;

/// <summary>
/// The path between a client and the server, that takes time, loses some of what it carries, and carries only so much of it. Its time is made up: what a connection does over
/// it is the same each time, however busy the machine is. The client sends again what the server does not acknowledge, after a while.
/// </summary>
internal sealed class QuicPath(QuicClient client, int seed)
{
    private const int AckDelay = 5_000, MostOfAcknowledgment = 200;

    private readonly Random _random = new(seed);
    private readonly PriorityQueue<(bool ToServer, byte[] Datagram), (long At, long Order)> _carried = new();
    private readonly Dictionary<(int Space, long Number), (byte[] Payload, long SentAt)> _unheard = [];
    private long _order;
    private double _freeAt;
    private int _heard, _toAcknowledge;
    private long _acknowledgeBy = long.MaxValue, _askBy = long.MaxValue, _lookAt, _until = long.MaxValue;

    /// <summary>One way, in microseconds, and how much more it may take.</summary>
    public int Delay { get; init; } = 10_000;

    public int Jitter { get; init; }

    /// <summary>The part of the datagrams that is lost, whatever their number; and of those of the client that come twice.</summary>
    public double Lost { get; init; }

    public double Doubled { get; init; }

    /// <summary>What it carries to the client in a microsecond, and the bytes that may wait for that. The others are lost.</summary>
    public double Rate { get; init; } = double.PositiveInfinity;

    public int Queue { get; init; } = int.MaxValue;

    /// <summary>Called when something of a stream has come to the server: who serves it goes on by itself, and is to be waited for before the time goes on.</summary>
    public Action Served { get; init; } = static () => { };

    public int Carried { get; private set; }

    public int Dropped { get; private set; }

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
    }

    private void Hear()
    {
        for (; _heard < client.Heard.Count; _heard++)
        {
            Heard one = client.Heard[_heard];
            if (one.Type != FrameType.Ack)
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
            long next = Math.Min(Math.Min(_lookAt, _until), Math.Min(_acknowledgeBy, _askBy));
            if (_unheard.Count > 0)
                next = Math.Min(next, _unheard.Values.Min(static u => u.SentAt) + Patience);
            bool isCarried = _carried.TryPeek(out _, out (long At, long Order) first) && first.At <= next;
            client.Now = Math.Max(client.Now, isCarried ? first.At : next);
            Assert.True(client.Now <= until, "It does not come.");
            Assert.False(client.Link.IsGone);
            if (!isCarried)
                continue;
            (bool toServer, byte[] datagram) = _carried.Dequeue();
            if (!toServer)
            {
                client.Take(datagram);
                continue;
            }

            int length = datagram.Length;
            client.Link.Receive(datagram, client.Now);
            if (length > MostOfAcknowledgment && client.Link.IsAgreed)
                Served();
        }
    }

    private long Patience => 3 * (2 * Delay + Jitter) + 30_000;

    /// <summary>Each end sends what it has to by now.</summary>
    private void Look()
    {
        Hear();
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
        var room = new byte[1200];
        for (int length; (length = client.Link.Write(room, client.Now)) > 0;)
            Carry(toServer: false, room[..length]);
        _lookAt = client.Link.LookAt;
        Assert.True(_lookAt > client.Now); // or it would be asked for ever
    }

    private void Carry(bool toServer, byte[] datagram)
    {
        if (_random.NextDouble() < Lost)
            return;
        long at = client.Now + Delay + (Jitter > 0 ? _random.Next(Jitter) : 0);
        if (!toServer)
        {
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

        _carried.Enqueue((toServer, datagram), (at, _order++));
        if (toServer && _random.NextDouble() < Doubled)
            _carried.Enqueue((true, [.. datagram]), (at + Delay, _order++));
    }
}
