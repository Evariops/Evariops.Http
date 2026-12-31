using System.Runtime.Versioning;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Quic;

/// <summary>The ports of an endpoint, by io_uring: each ring has one, and what comes there is taken by its thread.</summary>
[SupportedOSPlatform("linux")]
internal sealed class UdpRings(QuicEndpoint endpoint) : IRingDatagramReceiver
{
    private sealed class Port(RingDatagramPort port) : UdpPort
    {
        public override bool CanMark => true;

        public override void Send(ReadOnlySpan<byte> datagrams, UdpPeer to, Mark mark = Mark.None) =>
            port.Send(datagrams, QuicLink.LeastDatagram, to.Path, (RingDatagramMark)mark);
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
