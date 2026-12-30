using System.Buffers;
using System.Runtime.Versioning;
using Evariops.IO.Rings.Transport;

namespace Evariops.Http.Quic;

/// <summary>The ports of an endpoint, by io_uring: each ring has one, and what comes there is taken by its thread.</summary>
[SupportedOSPlatform("linux")]
internal sealed class UdpRings(QuicEndpoint endpoint) : IRingDatagramReceiver
{
    private sealed class Port(RingDatagramPort port) : UdpPort
    {
        public override IMemoryOwner<byte> Rent() => port.Rent();

        public override bool CanMark => true;

        public override ValueTask SendAsync(IMemoryOwner<byte> room, int length, UdpPeer to, Mark mark = Mark.None)
        {
            port.Send((RingDatagrams)room, length, QuicLink.LeastDatagram, to.Path, (RingDatagramMark)mark);
            return default;
        }
    }

    public void Receive(RingDatagramPort port, Span<byte> datagrams, int size, RingDatagramMark mark, in RingDatagramPath from)
    {
        var ours = (Port)(port.State ??= new Port(port));
        for (; datagrams.Length > size; datagrams = datagrams[size..])
            endpoint.Take(ours, datagrams[..size], from, (Mark)mark);
        endpoint.Take(ours, datagrams, from, (Mark)mark);
    }

    public void EndReceive(RingDatagramPort port) => QuicEndpoint.Answer((Port)port.State!);
}
