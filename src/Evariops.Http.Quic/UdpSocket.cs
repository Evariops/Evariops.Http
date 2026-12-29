using System.Net;
using System.Net.Sockets;

namespace Evariops.Http.Quic;

/// <summary>
/// A socket of UDP on the port of an endpoint, by .NET. There are several on one port: the kernel shares the clients among them, and what comes from one address always goes to
/// the same.
/// </summary>
internal sealed class UdpSocket : IDisposable
{
    /// <summary>The datagrams that may leave by one call: the kernel, or the network card, cuts them apart. As many as an IP packet could hold.</summary>
    public const int MostTogether = 54;

    /// <summary>The bytes of the largest datagram that there is.</summary>
    public const int MostBytes = 65_535;

    private const int BufferSize = 4 * 1024 * 1024; // of the kernel, which gives no more than it is told to (net.core.rmem_max)

    private readonly Socket _socket;
    private volatile bool _sendsTogether;

    private UdpSocket(Socket socket) => _socket = socket;

    public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

    public AddressFamily Family => _socket.AddressFamily;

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

    /// <summary>The next datagram, and who sent it.</summary>
    /// <exception cref="ObjectDisposedException">The socket is closed; or a <see cref="SocketException"/> says so.</exception>
    public ValueTask<int> ReceiveAsync(Memory<byte> into, SocketAddress from) => _socket.ReceiveFromAsync(into, SocketFlags.None, from);

    /// <summary>
    /// Sends datagrams that lie one behind the other, all of <see cref="QuicLink.LeastDatagram"/> bytes but the last, which may have less. One that does not leave is lost, as
    /// it may be on its way.
    /// </summary>
    public ValueTask SendAsync(ReadOnlyMemory<byte> datagrams, SocketAddress to)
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

    public void Dispose() => _socket.Dispose();
}
