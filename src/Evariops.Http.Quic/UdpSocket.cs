using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Quic;

/// <summary>The ports of an endpoint, by .NET: each is a socket, that a task receives from.</summary>
internal sealed class UdpSockets : IAsyncDisposable
{
    private readonly UdpSocket[] _sockets;
    private readonly Task[] _receiving;

    /// <exception cref="SocketException">The address cannot be listened to: another process, or another endpoint, does.</exception>
    public UdpSockets(IPEndPoint address, int count, QuicEndpoint endpoint)
    {
        _sockets = UdpSocket.Open(address, count);
        Address = _sockets[0].Address;
        _receiving = [.. _sockets.Select(socket => Task.Run(() => socket.ReceiveAllAsync(endpoint)))];
    }

    public IPEndPoint Address { get; }

    public async ValueTask DisposeAsync()
    {
        foreach (UdpSocket socket in _sockets)
            socket.Dispose();
        await Task.WhenAll(_receiving).ConfigureAwait(false);
    }
}

/// <summary>A socket of UDP, by .NET. An answer leaves from the address that the system chooses, on a machine that has several, and what routers say is not told.</summary>
internal sealed class UdpSocket : UdpPort, IDisposable
{
    private const int MostBytes = 65_535; // of the largest datagram that there is
    private const int MostTouched = 32;   // connections that something came for, before any answers
    private const int MostKept = 64;      // rooms that wait to be written to, once a rush is over

    private const int BufferSize = 4 * 1024 * 1024; // of the kernel, which gives no more than it is told to (net.core.rmem_max)

    private readonly Socket _socket;
    private readonly ConcurrentQueue<Room> _rooms = new();
    private volatile bool _sendsTogether, _isClosed;

    private UdpSocket(Socket socket) => _socket = socket;

    public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>Whether several datagrams leave by one call. Not where the network card, and the kernel for it, would not cut them.</summary>
    public bool SendsTogether
    {
        get => _sendsTogether;
        set => _sendsTogether = value;
    }

    /// <summary>So many sockets on one port.</summary>
    /// <exception cref="SocketException">The address cannot be listened to: another process, or another endpoint, does.</exception>
    public static UdpSocket[] Open(IPEndPoint address, int count)
    {
        var sockets = new List<UdpSocket>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var socket = new UdpSocket(new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp));
                sockets.Add(socket);
                socket.Bind(address, isFirst: i == 0);
                address = new IPEndPoint(address.Address, socket.Address.Port);
            }

            return [.. sockets];
        }
        catch
        {
            sockets.ForEach(static s => s.Dispose());
            throw;
        }
    }

    private void Bind(IPEndPoint address, bool isFirst)
    {
        const int SocketLevel = 1, ReusePort = 15, Ip = 0, IpDiscover = 10, IpV6 = 41, IpV6Discover = 23, Udp = 17, UdpSegment = 103;
        const int Probe = 3; // whole or not at all, whatever the kernel thinks of the path (RFC 9000, 14)
        (_socket.ReceiveBufferSize, _socket.SendBufferSize) = (BufferSize, BufferSize);
        if (address.Address.Equals(IPAddress.IPv6Any))
            _socket.DualMode = true;

        // The first takes the port for itself, and fails if somebody has it: all that share one would get a part of its clients. Only then does it let the others in
        if (!isFirst)
            Set(SocketLevel, ReusePort, 1);
        _socket.Bind(address);
        if (isFirst)
            Set(SocketLevel, ReusePort, 1);
        TrySet(Ip, IpDiscover, Probe);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            TrySet(IpV6, IpV6Discover, Probe);
        _sendsTogether = TrySet(Udp, UdpSegment, QuicLink.LeastDatagram);
    }

    private void Set(int level, int name, int value) => _socket.SetRawSocketOption(level, name, BitConverter.GetBytes(value));

    private bool TrySet(int level, int name, int value)
    {
        try
        {
            Set(level, name, value);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // ---- What comes ---------------------------------------------------------------------------------------------------

    /// <summary>Gives the endpoint what comes, until the socket is closed. What it brings about is sent once nothing more waits here: several datagrams have one answer.</summary>
    public async Task ReceiveAllAsync(QuicEndpoint endpoint)
    {
        byte[] datagram = GC.AllocateUninitializedArray<byte>(MostBytes, pinned: true);
        var from = new SocketAddress(_socket.AddressFamily);
        while (!_isClosed)
        {
            try
            {
                ValueTask<int> receiving = _socket.ReceiveFromAsync(datagram, SocketFlags.None, from);
                if (!receiving.IsCompleted || Touched.Count >= MostTouched)
                    QuicEndpoint.Answer(this);
                int length = await receiving.ConfigureAwait(false);
                endpoint.Take(this, datagram.AsSpan(0, length), new RingDatagramPath(from));
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // It is closed, which the loop sees; or it says that another datagram did not go through, which is no news here
            }
            catch (Exception e)
            {
                endpoint.Tell(e);
            }
        }
    }

    // ---- What leaves --------------------------------------------------------------------------------------------------

    private sealed class Room(UdpSocket socket) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory { get; } = GC.AllocateUninitializedArray<byte>(MostTogether * QuicLink.LeastDatagram, pinned: true);

        public void Dispose()
        {
            if (socket._rooms.Count < MostKept)
                socket._rooms.Enqueue(this);
        }
    }

    public override IMemoryOwner<byte> Rent() => _rooms.TryDequeue(out Room? room) ? room : new Room(this);

    public override ValueTask SendAsync(IMemoryOwner<byte> room, int length, UdpPeer to, Mark mark = Mark.None)
    {
        ValueTask sending = SendAsync(room.Memory[..length], to.Address);
        if (!sending.IsCompletedSuccessfully)
            return WaitAsync(sending, room);
        room.Dispose();
        return default;
    }

    private static async ValueTask WaitAsync(ValueTask sending, IMemoryOwner<byte> room)
    {
        await sending.ConfigureAwait(false);
        room.Dispose();
    }

    private ValueTask SendAsync(ReadOnlyMemory<byte> datagrams, SocketAddress to)
    {
        if (datagrams.Length <= QuicLink.LeastDatagram || _sendsTogether)
        {
            try
            {
                ValueTask<int> sending = _socket.SendToAsync(datagrams, SocketFlags.None, to);
                if (!sending.IsCompleted)
                    return WaitAsync(sending, datagrams, to);
                sending.GetAwaiter().GetResult();
                return default;
            }
            catch (SocketException) when (datagrams.Length > QuicLink.LeastDatagram)
            {
                _sendsTogether = false; // this network card does not cut them, nor does the kernel for it
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return default;
            }
        }

        return SendEachAsync(datagrams, to);
    }

    private async ValueTask WaitAsync(ValueTask<int> sending, ReadOnlyMemory<byte> datagrams, SocketAddress to)
    {
        try
        {
            await sending.ConfigureAwait(false);
            return;
        }
        catch (SocketException) when (datagrams.Length > QuicLink.LeastDatagram)
        {
            _sendsTogether = false;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return;
        }

        await SendEachAsync(datagrams, to).ConfigureAwait(false);
    }

    private async ValueTask SendEachAsync(ReadOnlyMemory<byte> datagrams, SocketAddress to)
    {
        for (; !datagrams.IsEmpty; datagrams = datagrams[Math.Min(datagrams.Length, QuicLink.LeastDatagram)..])
        {
            try
            {
                await _socket.SendToAsync(datagrams[..Math.Min(datagrams.Length, QuicLink.LeastDatagram)], SocketFlags.None, to).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        _isClosed = true;
        _socket.Dispose();
    }
}
