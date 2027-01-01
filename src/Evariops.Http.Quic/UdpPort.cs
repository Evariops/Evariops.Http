using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Evariops.IO.Rings;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Quic;

/// <summary>
/// A port of an endpoint, by .NET's sockets (<see cref="UdpSocket"/>) or by the rings (<see cref="UdpRings"/>): what comes there is the endpoint's
/// (<see cref="QuicEndpoint.Take"/>), one thread at a time. An endpoint has several. The kernel shares the clients among them, and what comes from one always goes to the same.
/// </summary>
internal abstract class UdpPort
{
    /// <summary>The bytes that may leave by one call, in datagrams that the kernel, or the network card, cuts apart: as many as an IP packet could hold of the smallest.</summary>
    public const int MostTogether = 54 * QuicLink.LeastDatagram;

    /// <summary>Those that something came for, until they answer. Of the thread that receives.</summary>
    public List<QuicConnection> Touched { get; } = [];

    /// <summary>A moment by which what it gives now had come, and what it gave since it last answered (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>).</summary>
    public virtual long CameBefore => long.MaxValue;

    private const int MostKept = 256; // of what came together: 16 MB

    private KeptDatagrams? _kept; // that it gives now
    private int _keptInAll;

    /// <summary>
    /// For a datagram that cannot be read now, from the thread that receives, while it gives it: it stays where it is until it is released (<see cref="KeptDatagrams.Release"/>). Null: too much is kept already, and it is lost,
    /// as it might have been on its way.
    /// </summary>
    public KeptDatagrams? Keep(Span<byte> datagram, out Memory<byte> there)
    {
        there = default;
        if (_kept is null)
        {
            if (Volatile.Read(ref _keptInAll) >= MostKept || KeepAll() is not { } all)
                return null;
            Interlocked.Increment(ref _keptInAll);
            _kept = new KeptDatagrams(all, () => Interlocked.Decrement(ref _keptInAll));
        }

        there = _kept.Take(datagram);
        return _kept;
    }

    /// <summary>Has all that it gives now stay where it is, and takes other memory for what comes next. Null: there is none.</summary>
    protected abstract IMemoryOwner<byte>? KeepAll();

    /// <summary>It has given all that came together: the memory of that is its own again, or that of who has kept some.</summary>
    protected void HasGiven()
    {
        _kept?.Release();
        _kept = null;
    }

    /// <summary>Whether the thread that receives is always the same, which has times to keep (<see cref="TrySetAlarm"/>) and things to serve.</summary>
    public virtual bool IsRing => false;

    /// <summary>Whether the thread that asks is that one. Another does what it was to serve, when it has no time for that.</summary>
    public virtual bool IsHere => false;

    /// <summary>
    /// Has the thread that receives, which is to call this, do that after some time. Null: it does not, and the caller has a timer of its own for it. The alarm that it had for the same is set again, if it can be, which costs
    /// next to nothing when it is put off.
    /// </summary>
    public virtual RingAlarm? TrySetAlarm(TimeSpan after, Action<object?> action, object? state, RingAlarm? before = null) => null;

    /// <summary>Has the thread that receives do that as soon as it can, though it may be code of the application, or another.</summary>
    public virtual void Serve(Action<object?> action, object? state) => ThreadPool.UnsafeQueueUserWorkItem(action, state, preferLocal: false);

    /// <summary>Whether it tells what routers say of what comes, and says to them what it is told to.</summary>
    public virtual bool CanMark => false;

    /// <summary>
    /// Sends datagrams that lie one behind the other, all of the same size but the last, which may have less. When the kernel has no room for them, they wait until it has. One that does not
    /// leave is lost, as it may be on its way.
    /// </summary>
    /// <param name="room">Where they are, from its first byte on. It is given: the port has it from now on, whatever becomes of them, and the caller leaves it alone.</param>
    /// <param name="length">Their bytes, <see cref="MostTogether"/> at most.</param>
    /// <param name="size">Those of each: <see cref="QuicLink.LeastDatagram"/> at least.</param>
    /// <param name="to">Whom they are for.</param>
    /// <param name="mark">What each says to routers, if this can (<see cref="CanMark"/>).</param>
    public abstract void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None);

    /// <summary>Sends one now or never, from memory that is the caller's again as soon as this returns: what answers a client that there is no connection of.</summary>
    /// <param name="datagram">Its bytes: no more than every path takes.</param>
    /// <param name="to">Whom it is for.</param>
    public abstract void Send(ReadOnlySpan<byte> datagram, UdpPeer to);
}

/// <inheritdoc/>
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
