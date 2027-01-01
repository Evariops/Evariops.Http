using System.Runtime.Versioning;
using Evariops.IO.Rings;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Quic;

/// <summary>The ports of an endpoint, by io_uring: each ring has one, and what comes there is taken by its thread.</summary>
[SupportedOSPlatform("linux")]
internal sealed class UdpRings(QuicEndpoint endpoint) : IRingDatagramReceiver
{
    private static readonly RingLocal<object> s_rings = new(static () => new object()); // which are asked only whether they are there

    private sealed class Port(RingDatagramPort port) : UdpPort
    {
        public override bool CanMark => true;

        public override bool IsRing => true;

        public override bool IsHere => s_rings.Current is not null;

        public override long CameBefore => port.CameBefore;

        public override RingAlarm? TrySetAlarm(TimeSpan after, Action<object?> action, object? state) => port.TrySetAlarm(after, action, state);

        public override void Serve(Action<object?> action, object? state) => port.Serve(action, state);

        /// <summary>They leave now, which costs less than to have the ring send them with what else it has to say. Once the kernel has no room, the ring waits with what is left, and has the memory meanwhile.</summary>
        public override void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None)
        {
            Span<byte> datagrams = room.Memory.Span[..length];
            int left = port.Send(datagrams, size, to.Path, (RingDatagramMark)mark);
            if (left == length)
            {
                room.Dispose();
                return;
            }

            port.Send(room, room.KeepFrom(left, length), size, to.Path, (RingDatagramMark)mark);
        }

        public override void Send(ReadOnlySpan<byte> datagram, UdpPeer to) => port.Send(datagram, datagram.Length, to.Path);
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
