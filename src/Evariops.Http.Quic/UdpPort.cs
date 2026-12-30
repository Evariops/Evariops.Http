using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Quic;

/// <summary>
/// A port of an endpoint, by .NET's sockets (<see cref="UdpSocket"/>) or by the rings (<see cref="UdpRings"/>): what comes there is the endpoint's
/// (<see cref="QuicEndpoint.Take"/>), one thread at a time. An endpoint has several. The kernel shares the clients among them, and what comes from one always goes to the same.
/// </summary>
internal abstract class UdpPort
{
    /// <summary>The datagrams that may leave by one call: the kernel, or the network card, cuts them apart. As many as an IP packet could hold.</summary>
    public const int MostTogether = 54;

    /// <summary>Those that something came for, until they answer. Of the thread that receives.</summary>
    public List<QuicConnection> Touched { get; } = [];

    /// <summary>Whether it tells what routers say of what comes, and says to them what it is told to.</summary>
    public virtual bool CanMark => false;

    /// <summary>Room for <see cref="MostTogether"/> datagrams.</summary>
    public abstract IMemoryOwner<byte> Rent();

    /// <summary>
    /// Sends datagrams that lie one behind the other, all of <see cref="QuicLink.LeastDatagram"/> bytes but the last, which may have less. One that does not leave is lost, as
    /// it may be on its way.
    /// </summary>
    /// <param name="room">Where they are, of <see cref="Rent"/>. It is not the caller's any more.</param>
    /// <param name="length">All their bytes.</param>
    /// <param name="to">Whom they are for.</param>
    /// <param name="mark">What each says to routers, if this can (<see cref="CanMark"/>).</param>
    public abstract ValueTask SendAsync(IMemoryOwner<byte> room, int length, UdpPeer to, Mark mark = Mark.None);
}

/// <summary>Where a client is, as whoever carries the datagrams names it.</summary>
internal sealed class UdpPeer(in RingDatagramPath path) : IPath
{
    private const int PortAt = 2, PortSize = 2; // of a sockaddr_in and of a sockaddr_in6: behind the family, and before the rest

    private readonly RingDatagramPath _path = path;
    private SocketAddress? _address;

    /// <summary>Its address, and that of this machine which it speaks to, where that is known.</summary>
    public ref readonly RingDatagramPath Path => ref _path;

    /// <summary>Its address, for .NET.</summary>
    public SocketAddress Address => _address ??= Copy();

    public bool IsSame(IPath other) => _path.HasSameRemote(((UdpPeer)other)._path);

    public bool IsSameHost(IPath other)
    {
        ReadOnlySpan<byte> here = _path.Remote, there = ((UdpPeer)other)._path.Remote;
        return here[..PortAt].SequenceEqual(there[..PortAt]) && here[(PortAt + PortSize)..].SequenceEqual(there[(PortAt + PortSize)..]);
    }

    private SocketAddress Copy()
    {
        ReadOnlySpan<byte> from = _path.Remote;
        var address = new SocketAddress(from.Length > 16 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, from.Length);
        from.CopyTo(address.Buffer.Span);
        return address;
    }
}
