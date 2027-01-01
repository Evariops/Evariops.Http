using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Quic;

/// <summary>An address where HTTP/3 is listened to, over UDP: its datagrams go to the connections that they are of, and begin those that there are not.</summary>
internal sealed class QuicEndpoint : ServerListener
{
    // As HTTP/2 tells its clients: what one may send before it is read, on a stream and on all of them together
    private static readonly QuicLimits s_limits = new(ConnectionWindow: 1024 * 1024, StreamWindow: 512 * 1024, OneWayStreamWindow: 64 * 1024, Http3Connection.MostRequests,
        Http3Connection.MostOthers, IdleTimeout: 135_000);

    private readonly QuicLimits _limits;

    private const int MostCrowded = 16;     // times the backlog: the handshakes under way when no other begins
    private const int LeastDestination = 8; // bytes of the name that a client gives the server at first (RFC 9000, 7.2)

    private readonly IAsyncDisposable _ports;
    private readonly TlsOffer _offer;
    private readonly int _backlog; // the handshakes under way from which on a client has to show that it is at its address before anything is done for it
    private readonly Action<Exception> _failed;
    private readonly Action<TlsRefusal, IPEndPoint?>? _refused;
    private readonly EndpointSecrets _secrets = new();
    private readonly ConcurrentDictionary<ulong, QuicConnection> _connections = new();
    private readonly Channel<ServerConnection> _accepted = Channel.CreateUnbounded<ServerConnection>();
    private readonly bool _isServedByRings;
    private volatile bool _isUnbound;
    private int _handshakes;  // under way
    private int _served = 1;  // connections, and the endpoint itself as long as the server wants it

    /// <param name="address">Where to listen.</param>
    /// <param name="offer">What clients may agree on.</param>
    /// <param name="server">For whom.</param>
    /// <exception cref="SocketException">The address cannot be listened to.</exception>
    public QuicEndpoint(IPEndPoint address, TlsOffer offer, ListenerContext server)
    {
        const int MostSockets = 16; // on Linux, whose kernel shares the clients among the sockets of a port. Windows gives all to one of them
        _limits = LimitsOf(server.Options.Limits);
        (_offer, _backlog, Stopping, _failed, _refused) = (offer, server.Options.Backlog, server.Stopping, server.Failed, server.Refused);
        if (OperatingSystem.IsLinux() && server.Rings is not null)
        {
            _isServedByRings = !server.Options.HandlersMayBlock;
            IRingDatagramEndpoint ports = server.Rings.Bind(address, new UdpRings(this)); // from there on, datagrams come
            (_ports, Address) = (ports, ports.Address);
        }
        else
        {
            var ports = new UdpSockets(address, OperatingSystem.IsLinux() ? Math.Clamp(Environment.ProcessorCount / 2, 1, MostSockets) : 1, this);
            (_ports, Address) = (ports, ports.Address);
        }
    }

    /// <summary>A connection is silent for longer than the engine waits for a request: it is for that one to end it. And for no less than it is by default, for the client may be waiting for a handler.</summary>
    internal static QuicLimits LimitsOf(HttpServerLimits limits) => s_limits with { IdleTimeout = (int)Math.Clamp((limits.KeepAliveSeconds + 5L) * 1000, s_limits.IdleTimeout, int.MaxValue) };

    public override IPEndPoint Address { get; }

    public CancellationToken Stopping { get; }

    /// <summary>The time, in microseconds.</summary>
    public static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);

    /// <summary>The connections that are known, those that are over included until their clients have had the time to hear so.</summary>
    public int Known => _connections.Count;

    // ---- What comes ---------------------------------------------------------------------------------------------------

    /// <summary>Takes a datagram, for the connection that it is of. What it brings about is sent once <see cref="Answer"/> is called.</summary>
    /// <param name="port">Where it came. One thread at a time takes what comes to one.</param>
    /// <param name="datagram">Its bytes, which are written over.</param>
    /// <param name="from">Who sent it.</param>
    /// <param name="mark">What routers say on it.</param>
    public void Take(UdpPort port, Span<byte> datagram, in RingDatagramPath from, Mark mark = Mark.None)
    {
        if (Find(port, datagram, from, mark) is { } connection && !(port.Touched.Count > 0 && port.Touched[^1] == connection))
            port.Touched.Add(connection);
    }

    /// <summary>Nothing more waits at a port, or so much came that it is time to answer: several datagrams have one answer.</summary>
    public static void Answer(UdpPort port)
    {
        foreach (QuicConnection one in port.Touched)
            one.Answer();
        port.Touched.Clear();
    }

    /// <summary>Gives the connection that the datagram is of, if it is to answer.</summary>
    private QuicConnection? Find(UdpPort port, Span<byte> datagram, in RingDatagramPath from, Mark mark)
    {
        if (!PacketHeader.TryRead(datagram, EndpointSecrets.NameLength, out PacketHeader header))
            return null;
        long now = Now;
        if (Find(header.Destination) is not { } connection)
        {
            if (header.Kind != PacketKind.Initial)
            {
                AnswerStranger(port, header, datagram.Length, from);
                return null;
            }

            if (datagram.Length < QuicLink.LeastDatagram || header.Destination.Length < LeastDestination || Begin(port, header, from, now) is not { } begun)
                return null;
            connection = begun;
        }

        return connection.Take(datagram, from, mark, now, port.CameBefore) ? connection : null;
    }

    private QuicConnection? Find(ReadOnlySpan<byte> name) =>
        name.Length == EndpointSecrets.NameLength && _connections.TryGetValue(BinaryPrimitives.ReadUInt64LittleEndian(name), out QuicConnection? connection) ? connection : null;

    /// <summary>The connection that a first packet is of: it may be the second of them, for a hello takes several. Null when it gets none.</summary>
    private QuicConnection? Begin(UdpPort port, in PacketHeader header, in RingDatagramPath from, long now)
    {
        ulong name = _secrets.NameOf(header.Destination, from.Remote);
        if (_connections.TryGetValue(name, out QuicConnection? connection))
            return connection;
        if (_isUnbound)
        {
            Span<byte> refusal = stackalloc byte[QuicLink.LeastDatagram];
            port.Send(refusal[..OtherPackets.WriteRefusal(refusal, _offer.Cryptography, header)], new UdpPeer(from));
            return null;
        }

        int handshakes = Volatile.Read(ref _handshakes);
        if (!_secrets.TryReadToken(header.Token, from.Remote, now, out ReadOnlySpan<byte> beforeRetry) && handshakes >= _backlog)
        {
            SendRetry(port, header, from, now);
            return null;
        }

        if (handshakes >= (long)MostCrowded * _backlog)
            return null; // it asks again
        Span<byte> own = stackalloc byte[EndpointSecrets.NameLength], resetToken = stackalloc byte[OtherPackets.ResetTokenLength];
        BinaryPrimitives.WriteUInt64LittleEndian(own, name);
        _secrets.WriteResetToken(resetToken, own);
        var client = new UdpPeer(from);
        connection = new QuicConnection(this, port, client, name, _isServedByRings);
        connection.Begin(new QuicLink(_offer, header, own, resetToken, _limits, beforeRetry, now, connection.HasToSend, client, port.CanMark, connection.Lane));
        Interlocked.Increment(ref _handshakes);
        QuicConnection there = _connections.GetOrAdd(name, connection); // another port may have had the same, if the client's address was another's meanwhile
        if (there != connection)
        {
            connection.Forget();
            return there;
        }

        return connection;
    }

    // Those that have no connection are answered by one datagram, that is shorter than theirs, and nothing is kept of them

    private void SendRetry(UdpPort port, in PacketHeader header, in RingDatagramPath from, long now)
    {
        Span<byte> name = stackalloc byte[EndpointSecrets.NameLength], token = stackalloc byte[EndpointSecrets.TokenLength(header.Destination)];
        RandomNumberGenerator.Fill(name);
        _secrets.WriteToken(token, header.Destination, from.Remote, now);
        Span<byte> retry = stackalloc byte[QuicLink.LeastDatagram];
        port.Send(retry[..OtherPackets.WriteRetry(retry, header, name, token)], new UdpPeer(from));
    }

    private void AnswerStranger(UdpPort port, in PacketHeader header, int length, in RingDatagramPath from)
    {
        Span<byte> answer = stackalloc byte[QuicLink.LeastDatagram];
        int answered = 0;
        if (header.Kind == PacketKind.OtherVersion && length >= QuicLink.LeastDatagram)
        {
            answered = OtherPackets.WriteVersions(answer, header);
        }
        else if (header.Kind == PacketKind.OneRtt)
        {
            Span<byte> token = stackalloc byte[OtherPackets.ResetTokenLength];
            _secrets.WriteResetToken(token, header.Destination);
            answered = OtherPackets.WriteReset(answer, length, token);
        }

        if (answered > 0)
            port.Send(answer[..answered], new UdpPeer(from));
    }

    // ---- The connections ------------------------------------------------------------------------------------------------

    public void EndHandshake() => Interlocked.Decrement(ref _handshakes);

    /// <summary>The handshake of a connection is over, and it is for the server to serve.</summary>
    public void Accept(QuicConnection connection)
    {
        Interlocked.Increment(ref _served);
        if (!_accepted.Writer.TryWrite(connection))
            connection.Refuse(_failed); // the server has begun to stop
    }

    /// <summary>
    /// The server has done with a connection that it was given. Once it has with all of them, and with the endpoint, nothing more is sent nor heard: the address is free when this
    /// is over.
    /// </summary>
    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Decrement(ref _served) != 0)
            return;
        await _ports.DisposeAsync().ConfigureAwait(false);
        foreach (QuicConnection connection in _connections.Values)
            connection.Forget();
    }

    /// <summary>Nothing more is to be known of a connection.</summary>
    public void Forget(ulong name, QuicConnection connection) => _connections.TryRemove(new KeyValuePair<ulong, QuicConnection>(name, connection));

    public void Tell(Exception e) => _failed(e);

    public void Tell(TlsRefusal refusal, IPEndPoint? client) => _refused?.Invoke(refusal, client);

    // ---- For the server --------------------------------------------------------------------------------------------------

    /// <summary>Those whose handshake is over. One that fails is its client's doing, and the next is waited for.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ServerConnection?> AcceptAsync()
    {
        while (await _accepted.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            if (_accepted.Reader.TryRead(out ServerConnection? connection))
                return connection;
        }

        return null;
    }

    public override ValueTask UnbindAsync()
    {
        _isUnbound = true;
        _accepted.Writer.TryComplete();
        return default;
    }

    /// <summary>The ports stay as long as a connection is served by them.</summary>
    public override async ValueTask DisposeAsync()
    {
        await UnbindAsync().ConfigureAwait(false);
        while (_accepted.Reader.TryRead(out ServerConnection? connection))
            connection.Refuse(_failed); // nobody waits for it: the server did not start
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
            await ReleaseAsync().ConfigureAwait(false);
    }

    private int _isDisposed;
}
