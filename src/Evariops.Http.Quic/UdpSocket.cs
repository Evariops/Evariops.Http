using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Evariops.Http.Buffers;
using Evariops.Http.Protocol;
using Evariops.IO.Rings.Network;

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
    private const int MostWait = 20;      // milliseconds, for the kernel to have room for what leaves
    private const int MostWaiting = 64;   // of what other threads have to send, while one does

    private const int BufferSize = 4 * 1024 * 1024; // of the kernel, which gives no more than it is told to (net.core.rmem_max)

    private readonly Socket _socket;
    private readonly Lane _cutting;     // of what is longer than one datagram
    private int _cutsAt = QuicLink.LeastDatagram; // what is longer, into datagrams of so many bytes: never less than what every path takes. Of that lane
    private int _waiting;                         // for who is in that lane to send them
    private volatile bool _sendsTogether, _isClosed;

    private volatile Action<Exception>? _failed;

    private UdpSocket(Socket socket)
    {
        _socket = socket;
        _cutting = new Lane(failed: e => _failed?.Invoke(e), mostForOthers: 4); // who sends has a connection that waits for him
    }

    public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

    private long _cameBefore = long.MaxValue;

    public override long CameBefore => _cameBefore;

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
        const int Ip = 0, IpV6 = 41, Probe = 3; // whole or not at all, whatever the kernel thinks of the path (RFC 9000, 14)
        (int discover, int discoverV6) = OperatingSystem.IsWindows() ? (71, 71) : (10, 23);
        (_socket.ReceiveBufferSize, _socket.SendBufferSize) = (BufferSize, BufferSize);
        _socket.SendTimeout = MostWait;
        if (address.Address.Equals(IPAddress.IPv6Any))
            _socket.DualMode = true;
        if (OperatingSystem.IsWindows())
        {
            HearNothingOfOthers();
            _socket.Bind(address);
        }
        else
        {
            Share(address, isFirst);
        }

        TrySet(Ip, discover, Probe);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            TrySet(IpV6, discoverV6, Probe);
        _sendsTogether = TryCut(QuicLink.LeastDatagram);
    }

    /// <summary>One of several that have the same port, on Linux.</summary>
    private void Share(IPEndPoint address, bool isFirst)
    {
        const int SocketLevel = 1, ReusePort = 15;

        // The first takes the port for itself, and fails if somebody has it: all that share one would get a part of its clients. Only then does it let the others in
        if (!isFirst)
            Set(SocketLevel, ReusePort, 1);
        _socket.Bind(address);
        if (isFirst)
            Set(SocketLevel, ReusePort, 1);
    }

    /// <summary>Windows fails to receive once a datagram that was sent did not go through, though the next one that waits is of another client: anybody could have it fail as often as they like.</summary>
    [SupportedOSPlatform("windows")]
    private void HearNothingOfOthers()
    {
        const int ConnectionReset = unchecked((int)0x9800000C), NetworkReset = unchecked((int)0x9800000F); // SIO_UDP_CONNRESET, SIO_UDP_NETRESET
        byte[] no = new byte[sizeof(int)];
        _socket.IOControl(ConnectionReset, no, null);
        _socket.IOControl(NetworkReset, no, null);
    }

    /// <summary>Has the kernel, or the network card, cut what is longer than that.</summary>
    private bool TryCut(int size) => TrySet(level: 17, OperatingSystem.IsWindows() ? 2 : 103, size);

    private void Set(int level, int name, int value) => _socket.SetRawSocketOption(level, name, BitConverter.GetBytes(value));

    private bool TrySet(int level, int name, int value)
    {
        try
        {
            Set(level, name, value);
            return true;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    // ---- What comes ---------------------------------------------------------------------------------------------------

    private byte[] _datagram = Arrays.Shared.Rent(MostBytes); // that comes next, or that it gives

    protected override IMemoryOwner<byte> KeepAll()
    {
        var kept = new Kept(_datagram);
        _datagram = Arrays.Shared.Rent(MostBytes);
        return kept;
    }

    private sealed class Kept(byte[] array) : IMemoryOwner<byte>
    {
        private byte[]? _array = array;

        public Memory<byte> Memory => _array;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _array, null) is { } array)
                Arrays.Shared.Return(array);
        }
    }

    /// <summary>Gives the endpoint what comes, until the socket is closed. What it brings about is sent once nothing more waits here: several datagrams have one answer.</summary>
    public async Task ReceiveAllAsync(QuicEndpoint endpoint)
    {
        _failed = endpoint.Tell;
        var from = new SocketAddress(_socket.AddressFamily);
        while (!_isClosed)
        {
            try
            {
                ValueTask<int> receiving = _socket.ReceiveFromAsync(_datagram.AsMemory(0, MostBytes), SocketFlags.None, from);
                if (!receiving.IsCompleted || Touched.Count >= MostTouched)
                    QuicEndpoint.Answer(this);
                int length = await receiving.ConfigureAwait(false);
                _cameBefore = Stopwatch.GetTimestamp();
                endpoint.Take(this, _datagram.AsSpan(0, length), new RingDatagramPath(from));
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // It is closed, which the loop sees; or it says that another datagram did not go through, which is no news here
            }
            catch (Exception e)
            {
                endpoint.Tell(e);
            }

            HasGiven();
        }
    }

    // ---- What leaves --------------------------------------------------------------------------------------------------

    public override void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None)
    {
        if (length <= QuicLink.LeastDatagram)
        {
            using (room)
                TrySend(room.Memory.Span[..length], to.Address); // which nothing cuts, whatever others send meanwhile
            return;
        }

        if (_cutting.TryEnter(out Lane.Turn turn)) // where the socket cuts is the same for all that it sends
        {
            using (turn)
            using (room)
                SendCut(room.Memory.Span[..length], size, to.Address);
            return;
        }

        if (Interlocked.Increment(ref _waiting) <= MostWaiting)
        {
            _cutting.Do(static l => l.Port.Send(l), new Left(this, room, length, size, to));
            return;
        }

        Interlocked.Decrement(ref _waiting);
        room.Dispose(); // as the kernel does when it has no room for more, and as any router: whoever sends too much hears nothing of it
    }

    /// <summary>What somebody had to send while another thread did.</summary>
    private sealed record Left(UdpSocket Port, UdpRoom Room, int Length, int Size, UdpPeer To);

    private void Send(Left left)
    {
        Interlocked.Decrement(ref _waiting);
        using (left.Room)
            SendCut(left.Room.Memory.Span[..left.Length], left.Size, left.To.Address);
    }

    public override void Send(ReadOnlySpan<byte> datagram, UdpPeer to) => TrySend(datagram, to.Address);

    /// <summary>
    /// By the call that does not come back before the kernel has the datagrams, which it nearly always takes at once: it waits for <see cref="MostWait"/> at the most, and they are lost then. Those of
    /// .NET that are awaited share what they send with among all the threads that send by a socket, and one may take the address of another away (.NET 10 and 11: SendToAsync, with a SocketAddress).
    /// </summary>
    private void SendCut(ReadOnlySpan<byte> datagrams, int size, SocketAddress to)
    {
        if (_cutsAt != size && TryCut(size))
            _cutsAt = size;
        if (datagrams.Length > size && _sendsTogether && _cutsAt == size)
        {
            SocketError error = TrySend(datagrams, to);
            if (error is SocketError.Success or SocketError.TimedOut or SocketError.OperationAborted)
                return;
            _sendsTogether &= error == SocketError.MessageSize; // else this network card does not cut them, nor does the kernel for it
        }

        for (; !datagrams.IsEmpty; datagrams = datagrams[Math.Min(datagrams.Length, size)..])
            TrySend(datagrams[..Math.Min(datagrams.Length, size)], to);
    }

    private SocketError TrySend(ReadOnlySpan<byte> datagrams, SocketAddress to)
    {
        try
        {
            _socket.SendTo(datagrams, SocketFlags.None, to);
            return SocketError.Success;
        }
        catch (SocketException e)
        {
            return e.SocketErrorCode; // or it says that another did not go through
        }
        catch (ObjectDisposedException)
        {
            return SocketError.OperationAborted;
        }
    }

    public void Dispose()
    {
        _isClosed = true;
        _socket.Dispose();
    }
}
