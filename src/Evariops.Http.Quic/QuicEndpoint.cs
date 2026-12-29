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

namespace Evariops.Http.Quic;

/// <summary>An address where HTTP/3 is listened to, over UDP: its datagrams go to the connections that they are of, and begin those that there are not.</summary>
internal sealed class QuicEndpoint : ServerListener
{
    // As HTTP/2 tells its clients: what one may send before it is read, on a stream and on all of them together
    private static readonly QuicLimits s_limits = new(ConnectionWindow: 1024 * 1024, StreamWindow: 512 * 1024, OneWayStreamWindow: 64 * 1024, Http3Connection.MostRequests,
        Http3Connection.MostOthers, IdleTimeout: 135_000); // more than an engine waits for a request

    private const int MostTouched = 32;     // datagrams that are taken before anything is answered
    private const int MostCrowded = 16;     // times the backlog: the handshakes under way when no other begins
    private const int LeastDestination = 8; // bytes of the name that a client gives the server at first (RFC 9000, 7.2)

    private readonly UdpSocket[] _sockets;
    private readonly TlsOffer _offer;
    private readonly int _backlog;
    private readonly Action<Exception> _failed;
    private readonly EndpointSecrets _secrets = new();
    private readonly ConcurrentDictionary<ulong, QuicConnection> _connections = new();
    private readonly Channel<ServerConnection> _accepted = Channel.CreateUnbounded<ServerConnection>();
    private volatile bool _isUnbound, _isClosed;
    private int _handshakes;  // under way
    private int _served = 1;  // connections, and the endpoint itself as long as the server wants it

    /// <param name="address">Where to listen.</param>
    /// <param name="offer">What clients may agree on.</param>
    /// <param name="backlog">The handshakes under way from which on a client has to show that it is at its address before anything is done for it.</param>
    /// <param name="stopping">Cancelled when the server stops.</param>
    /// <param name="failed">Told of what is no client's doing.</param>
    /// <exception cref="SocketException">The address cannot be listened to.</exception>
    public QuicEndpoint(IPEndPoint address, TlsOffer offer, int backlog, CancellationToken stopping, Action<Exception> failed)
    {
        const int MostSockets = 16;
        (_offer, _backlog, Stopping, _failed) = (offer, backlog, stopping, failed);
        _sockets = UdpSocket.Open(address, Math.Clamp(Environment.ProcessorCount / 2, 1, MostSockets));
        Address = _sockets[0].Address;
        foreach (UdpSocket socket in _sockets)
            _ = Task.Run(() => ReceiveAsync(socket), CancellationToken.None);
    }

    public override IPEndPoint Address { get; }

    public CancellationToken Stopping { get; }

    /// <summary>The time, in microseconds.</summary>
    public static long Now => Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);

    /// <summary>The connections that are known, those that are over included until their clients have had the time to hear so.</summary>
    public int Known => _connections.Count;

    // ---- What comes ---------------------------------------------------------------------------------------------------

    /// <summary>Takes what comes by a socket. What it brings about is sent once nothing more waits there: several datagrams have one answer.</summary>
    private async Task ReceiveAsync(UdpSocket socket)
    {
        byte[] datagram = GC.AllocateUninitializedArray<byte>(UdpSocket.MostBytes, pinned: true);
        var from = new SocketAddress(socket.Family);
        var touched = new List<QuicConnection>(MostTouched);
        while (!_isClosed)
        {
            try
            {
                ValueTask<int> receiving = socket.ReceiveAsync(datagram, from);
                if (!receiving.IsCompleted || touched.Count >= MostTouched)
                {
                    foreach (QuicConnection one in touched)
                        one.Answer();
                    touched.Clear();
                }

                int length = await receiving.ConfigureAwait(false);
                if (Take(socket, datagram.AsSpan(0, length), from) is { } connection && !(touched.Count > 0 && touched[^1] == connection))
                    touched.Add(connection);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // It is closed, which the loop sees; or it says that another datagram did not go through, which is no news here
            }
            catch (Exception e)
            {
                _failed(e);
            }
        }
    }

    /// <summary>Gives the connection that the datagram is of, if it is to answer.</summary>
    private QuicConnection? Take(UdpSocket socket, Span<byte> datagram, SocketAddress from)
    {
        if (!PacketHeader.TryRead(datagram, EndpointSecrets.NameLength, out PacketHeader header))
            return null;
        long now = Now;
        if (Find(header.Destination) is not { } connection)
        {
            if (header.Kind != PacketKind.Initial)
            {
                AnswerStranger(socket, header, datagram.Length, from);
                return null;
            }

            if (datagram.Length < QuicLink.LeastDatagram || header.Destination.Length < LeastDestination || Begin(socket, header, from, now) is not { } begun)
                return null;
            connection = begun;
        }

        // A client does not move: it was told that it may not. Whoever has read one of its packets on the way could else have the connection come to him (RFC 9000, 9)
        return connection.IsOf(from) && connection.Take(datagram, now) ? connection : null;
    }

    private QuicConnection? Find(ReadOnlySpan<byte> name) =>
        name.Length == EndpointSecrets.NameLength && _connections.TryGetValue(BinaryPrimitives.ReadUInt64LittleEndian(name), out QuicConnection? connection) ? connection : null;

    /// <summary>The connection that a first packet is of: it may be the second of them, for a hello takes several. Null when it gets none.</summary>
    private QuicConnection? Begin(UdpSocket socket, in PacketHeader header, SocketAddress from, long now)
    {
        ulong name = _secrets.NameOf(header.Destination, from);
        if (_connections.TryGetValue(name, out QuicConnection? connection))
            return connection;
        if (_isUnbound)
        {
            var refusal = new byte[QuicLink.LeastDatagram];
            _ = socket.SendAsync(refusal.AsMemory(0, OtherPackets.WriteRefusal(refusal, header)), from);
            return null;
        }

        int handshakes = Volatile.Read(ref _handshakes);
        if (!_secrets.TryReadToken(header.Token, from, now, out ReadOnlySpan<byte> beforeRetry) && handshakes >= _backlog)
        {
            SendRetry(socket, header, from, now);
            return null;
        }

        if (handshakes >= (long)MostCrowded * _backlog)
            return null; // it asks again
        Span<byte> own = stackalloc byte[EndpointSecrets.NameLength], resetToken = stackalloc byte[OtherPackets.ResetTokenLength];
        BinaryPrimitives.WriteUInt64LittleEndian(own, name);
        _secrets.WriteResetToken(resetToken, own);
        connection = new QuicConnection(this, socket, Copy(from), name);
        connection.Begin(new QuicLink(_offer, header, own, resetToken, s_limits, beforeRetry, now, connection.Schedule));
        Interlocked.Increment(ref _handshakes);
        QuicConnection there = _connections.GetOrAdd(name, connection); // another socket may have had the same, if the client's address was another's meanwhile
        if (there != connection)
        {
            connection.Forget();
            return there;
        }

        return connection;
    }

    private static SocketAddress Copy(SocketAddress address)
    {
        var copy = new SocketAddress(address.Family, address.Size);
        address.Buffer.Span[..address.Size].CopyTo(copy.Buffer.Span);
        return copy;
    }

    // Those that have no connection are answered by one datagram, that is shorter than theirs, and nothing is kept of them

    private void SendRetry(UdpSocket socket, in PacketHeader header, SocketAddress from, long now)
    {
        Span<byte> name = stackalloc byte[EndpointSecrets.NameLength], token = stackalloc byte[EndpointSecrets.TokenLength(header.Destination)];
        RandomNumberGenerator.Fill(name);
        _secrets.WriteToken(token, header.Destination, from, now);
        var retry = new byte[QuicLink.LeastDatagram];
        _ = socket.SendAsync(retry.AsMemory(0, OtherPackets.WriteRetry(retry, header, name, token)), from);
    }

    private void AnswerStranger(UdpSocket socket, in PacketHeader header, int length, SocketAddress from)
    {
        var answer = new byte[QuicLink.LeastDatagram];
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
            _ = socket.SendAsync(answer.AsMemory(0, answered), from);
    }

    // ---- The connections ------------------------------------------------------------------------------------------------

    public void EndHandshake() => Interlocked.Decrement(ref _handshakes);

    /// <summary>The handshake of a connection is over, and it is for the server to serve.</summary>
    public void Accept(QuicConnection connection)
    {
        Interlocked.Increment(ref _served);
        if (!_accepted.Writer.TryWrite(connection))
            connection.Refuse(); // the server has begun to stop
    }

    /// <summary>The server has done with a connection that it was given. Once it has with all of them, and with the endpoint, nothing more is sent nor heard.</summary>
    public void Release()
    {
        if (Interlocked.Decrement(ref _served) != 0)
            return;
        _isClosed = true;
        foreach (UdpSocket socket in _sockets)
            socket.Dispose();
        foreach (QuicConnection connection in _connections.Values)
            connection.Forget();
    }

    /// <summary>Nothing more is to be known of a connection.</summary>
    public void Forget(ulong name, QuicConnection connection) => _connections.TryRemove(new KeyValuePair<ulong, QuicConnection>(name, connection));

    public void Tell(Exception e) => _failed(e);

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

    /// <summary>The sockets stay as long as a connection is served by them.</summary>
    public override async ValueTask DisposeAsync()
    {
        await UnbindAsync().ConfigureAwait(false);
        while (_accepted.Reader.TryRead(out ServerConnection? connection))
            connection.Refuse(); // nobody waits for it: the server did not start
        if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
            Release();
    }

    private int _isDisposed;
}
