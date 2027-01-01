using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Quic;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Tests.Quic;

/// <summary>The ports of an endpoint where there is no io_uring: .NET's sockets.</summary>
public sealed class UdpSocketTests
{
    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>Many datagrams leave by one call where the kernel cuts them, and one by one elsewhere: they are the same.</summary>
    [Theory]
    [InlineData(true, 1200)]
    [InlineData(true, 1452)]
    [InlineData(true, 16_200)]
    [InlineData(false, 1200)]
    [InlineData(false, 1452)]
    [InlineData(false, 16_200)]
    public async Task Datagrams_leave_together_or_not(bool isTogether, int size)
    {
        using UdpSocket socket = UdpSocket.Open(new IPEndPoint(IPAddress.Loopback, 0), 1)[0];
        Assert.True(socket.SendsTogether); // the kernel does so over the loopback
        socket.SendsTogether = isTogether;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1024 * 1024 };
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var to = new UdpPeer(new RingDatagramPath(client.LocalEndPoint!.Serialize()));
        var sent = new byte[UdpPort.MostTogether / size * size];
        new Random(1).NextBytes(sent);
        foreach (int length in (int[])[1, 1200, 1201, size, size + 1, 3 * size, 3 * size + 500, sent.Length])
        {
            socket.Send(Room(sent.AsSpan(0, length)), length, size, to);
            var came = new byte[size + 1];
            for (int at = 0; at < length; at += size)
            {
                int count = await client.ReceiveAsync(came, Cancelled);
                Assert.Equal(sent.AsSpan(at, Math.Min(size, length - at)), came.AsSpan(0, count));
            }
        }

        Assert.Equal(isTogether, socket.SendsTogether);
    }

    private static UdpRoom Room(ReadOnlySpan<byte> datagrams)
    {
        UdpRoom room = UdpRoom.Take();
        datagrams.CopyTo(room.Memory.Span);
        return room;
    }

    /// <summary>Clients of one port take datagrams of several sizes: each is sent those of its own, whoever else is sent something meanwhile.</summary>
    [Fact]
    public async Task Many_send_at_once_each_of_its_own_size()
    {
        const int Each = 2_000;
        using UdpSocket port = UdpSocket.Open(new IPEndPoint(IPAddress.Loopback, 0), 1)[0];
        await Task.WhenAll(((int[])[1200, 1232, 1372, 1452, 8952, 16_200]).Select(size => Task.Run(() =>
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1024 * 1024, ReceiveTimeout = 10_000 };
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var to = new UdpPeer(new RingDatagramPath(client.LocalEndPoint!.Serialize()));
            byte[] came = new byte[size + 1];
            for (int i = 0; i < Each; i++)
            {
                port.Send(UdpRoom.Take(), 2 * size + 1, size, to);
                Assert.Equal((size, size, 1), (client.Receive(came), client.Receive(came), client.Receive(came)));
            }
        }, TestContext.Current.CancellationToken))).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
    }

    /// <summary>A handshake goes on while the server stops, and its datagrams go nowhere: that is no failure, neither for who sends them nor for who does it for another.</summary>
    [Fact]
    public async Task A_port_that_is_closed_takes_what_is_sent()
    {
        for (int i = 0; i < 50; i++)
        {
            UdpSocket port = UdpSocket.Open(new IPEndPoint(IPAddress.Loopback, 0), 1)[0];
            var to = new UdpPeer(new RingDatagramPath(port.Address.Serialize()));
            using var all = new Barrier(5);
            Task[] sending = [.. ((int[])[1200, 1452, 1232, 8952]).Select(size => Task.Factory.StartNew(() =>
            {
                all.SignalAndWait(TimeSpan.FromSeconds(20));
                for (int n = 0; n < 50; n++)
                    port.Send(UdpRoom.Take(), 2 * size + 1, size, to);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];
            all.SignalAndWait(Cancelled);
            port.Dispose();
            await Task.WhenAll(sending).WaitAsync(TimeSpan.FromSeconds(20), Cancelled);
        }
    }

    /// <summary>The sockets of a port share its clients, whoever they are.</summary>
    [Fact]
    public async Task A_port_has_several_sockets()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone shares the clients among them.");
        UdpSocket[] sockets = UdpSocket.Open(new IPEndPoint(IPAddress.Loopback, 0), 4);
        IPEndPoint address = sockets[0].Address;
        Assert.All(sockets, s => Assert.Equal(address, s.Address));
        Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(() => UdpSocket.Open(address, 4)).SocketErrorCode);
        for (int i = 0; i < 100; i++)
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await client.SendToAsync(new byte[1], address, Cancelled);
        }

        // The kernel says what waits in each: "0: 0100007F:1F90 00000000:0000 07 sending:waiting ...", and which one it is. It says so while others come and go, and tells one twice then, or leaves one out
        string here = $":{address.Port.ToString("X4", CultureInfo.InvariantCulture)} ";
        var each = new Dictionary<string, long>();
        for (int tries = 0; tries < 100 && each.Count < 4; tries++)
        {
            foreach (string[] line in File.ReadLines("/proc/net/udp").Where(line => line.Contains(here, StringComparison.Ordinal)).Select(static line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                each[line[9]] = long.Parse(line[4].Split(':')[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        long[] waiting = [.. each.Values];
        Assert.Equal(4, waiting.Length);
        Assert.All(waiting, w => Assert.InRange(w, 1, waiting.Sum() * 6 / 10));
        foreach (UdpSocket socket in sockets)
            socket.Dispose();
        UdpSocket.Open(address, 1)[0].Dispose(); // it is free
    }

    /// <summary>Connections of one port answer at once, each on its own thread: none takes the address of another away, nor its datagrams.</summary>
    [Fact]
    public async Task Many_send_at_once_each_to_its_own_client()
    {
        const int Clients = 8, Each = 20_000;
        using UdpSocket port = UdpSocket.Open(new IPEndPoint(IPAddress.Loopback, 0), 1)[0];
        var clients = new List<Socket>();
        try
        {
            for (int i = 0; i < Clients; i++)
            {
                clients.Add(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp));
                clients[i].Bind(new IPEndPoint(IPAddress.Loopback, 0));
            }

            await Task.WhenAll(clients.Select((client, number) => Task.Run(() =>
            {
                var to = new UdpPeer(new RingDatagramPath(((IPEndPoint)client.LocalEndPoint!).Serialize()));
                for (int i = 0; i < Each; i++)
                    port.Send([(byte)number], to);
            }, TestContext.Current.CancellationToken))).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            byte[] got = new byte[2];
            for (int i = 0; i < Clients; i++)
            {
                Assert.True(clients[i].Available > 0);
                while (clients[i].Available > 0)
                    Assert.Equal((1, i), (clients[i].Receive(got), got[0]));
            }
        }
        finally
        {
            clients.ForEach(static c => c.Dispose());
        }
    }
}
