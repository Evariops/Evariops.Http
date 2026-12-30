using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Transport;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Quic;

/// <summary>What an endpoint does of a port, whatever carries it: when it answers, on which thread, and that it gives back the room it takes.</summary>
public sealed class UdpPortTests : IAsyncDisposable
{
    /// <summary>A port whose datagrams a test hands over itself.</summary>
    private sealed class Port : UdpPort
    {
        private sealed class Room(Port port) : IMemoryOwner<byte>
        {
            private int _isBack;

            public Memory<byte> Memory { get; } = new byte[MostTogether * QuicLink.LeastDatagram];

            public void Dispose()
            {
                Assert.Equal(0, Interlocked.Exchange(ref _isBack, 1)); // twice would be somebody else's
                Interlocked.Decrement(ref port.Lent);
            }
        }

        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 * 1024 * 1024, SendBufferSize = 4 * 1024 * 1024 };
        private int _answering; // the thread that does
        private int _here;      // calls, since it began to

        public int Lent, Sent, SentHere, MostHere;

        public Port() => _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

        public override IMemoryOwner<byte> Rent()
        {
            Interlocked.Increment(ref Lent);
            return new Room(this);
        }

        public override ValueTask SendAsync(IMemoryOwner<byte> room, int length, UdpPeer to, Mark mark = Mark.None)
        {
            Interlocked.Increment(ref Sent);
            if (Volatile.Read(ref _answering) == Environment.CurrentManagedThreadId)
                (SentHere, MostHere) = (SentHere + 1, Math.Max(MostHere, ++_here));
            for (int at = 0; at < length; at += QuicLink.LeastDatagram)
                _socket.SendTo(room.Memory.Span[at..Math.Min(length, at + QuicLink.LeastDatagram)], SocketFlags.None, to.Address);
            room.Dispose();
            return default;
        }

        /// <summary>Hands over what comes, all that waits before anything is answered, until it is stopped.</summary>
        public void Carry(QuicEndpoint endpoint, CancellationToken stops)
        {
            var datagram = new byte[2000];
            var from = new SocketAddress(AddressFamily.InterNetwork);
            while (!stops.IsCancellationRequested)
            {
                if (!_socket.Poll(1000, SelectMode.SelectRead))
                    continue;
                while (_socket.Available > 0)
                    endpoint.Take(this, datagram.AsSpan(0, _socket.ReceiveFrom(datagram, SocketFlags.None, from)), new RingDatagramPath(from));
                Volatile.Write(ref _answering, Environment.CurrentManagedThreadId);
                _here = 0;
                QuicEndpoint.Answer(this);
                Volatile.Write(ref _answering, 0);
                Assert.Empty(Touched);
            }

            _socket.Dispose();
        }
    }

    private readonly TestIdentity _identity = new();
    private readonly List<Exception> _failures = [];
    private readonly Port _port = new();
    private readonly QuicEndpoint _endpoint;

    public UdpPortTests()
    {
        var context = new ListenerContext(new HttpServerOptions { Backlog = 1 }, null, CancellationToken.None, _failures.Add);
        _endpoint = new QuicEndpoint(new IPEndPoint(IPAddress.Loopback, 0), new TlsOffer([_identity.Server], ["h3"u8.ToArray()], UnderTest.Cryptography), context);
    }

    public async ValueTask DisposeAsync()
    {
        await _endpoint.DisposeAsync();
        _identity.Dispose();
        Assert.Empty(_failures);
    }

    /// <summary>The thread that receives answers what is short, and leaves what is long to others, for it has other clients.</summary>
    [Fact]
    public async Task The_thread_that_receives_answers_what_is_short()
    {
        byte[] large = new byte[3_000_000];
        new Random(1).NextBytes(large);
        Router router = new Router().Map(Verb.Get, "/", exchange =>
        {
            exchange.RespondWith("application/octet-stream"u8, large);
            return default;
        });
        Task serving = Task.Run(async () =>
        {
            ServerConnection connection = (await _endpoint.AcceptAsync())!;
            await connection.ServeAsync(router, null, isHttp2: false);
            await connection.EndAsync();
        }, TestContext.Current.CancellationToken);
        using var stops = new CancellationTokenSource();
        Task carrying = Task.Factory.StartNew(() => _port.Carry(_endpoint, stops.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await using (OpenSslQuic client = await OpenSslQuic.ConnectAsync(_port.Address, _identity.CertificateFile))
        {
            await (await client.OpenAsync(isBidirectional: false)).WriteAsync((byte[])[0, .. Frame(Settings)]);
            for (int i = 0; i < 3; i++)
            {
                using OpenSslQuic.Stream stream = await client.OpenAsync();
                await stream.WriteAsync(Block(Request("GET")), ends: true);
                Assert.Equal(large, BodyOf(Read(await stream.ReadAllAsync())));
            }

            client.Close(0x100);
            await serving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        await stops.CancelAsync();
        await carrying;
        Assert.InRange(_port.SentHere, 1, _port.Sent - 1);
        Assert.InRange(_port.MostHere, 1, 2); // and never more, however much the handler has to say meanwhile
        for (int i = 0; i < 1000 && Volatile.Read(ref _port.Lent) != 0; i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        Assert.Equal(0, _port.Lent);
    }

    /// <summary>A client whose port is another is where it was, for all that is known; and one that has another address is not.</summary>
    [Theory]
    [InlineData("10.1.2.3", 1000, "10.1.2.3", 1000, true, true)]
    [InlineData("10.1.2.3", 1000, "10.1.2.3", 2000, false, true)]
    [InlineData("10.1.2.3", 1000, "10.1.2.4", 1000, false, false)]
    [InlineData("2001:db8::1", 1000, "2001:db8::1", 2000, false, true)]
    [InlineData("2001:db8::1", 1000, "2001:db8::2", 1000, false, false)]
    [InlineData("::ffff:10.1.2.3", 1000, "::ffff:10.1.2.3", 2000, false, true)]
    [InlineData("10.1.2.3", 1000, "::ffff:10.1.2.3", 1000, false, false)]
    public void A_client_is_known_by_its_address(string one, int onePort, string other, int otherPort, bool isSame, bool isSameHost)
    {
        static UdpPeer Peer(string address, int port) => new(new RingDatagramPath(new IPEndPoint(IPAddress.Parse(address), port).Serialize()));
        Assert.Equal((isSame, isSameHost), (Peer(one, onePort).IsSame(Peer(other, otherPort)), Peer(one, onePort).IsSameHost(Peer(other, otherPort))));
        Assert.Equal(new IPEndPoint(IPAddress.Parse(one), onePort).Serialize(), Peer(one, onePort).Address);
    }

    /// <summary>What is said to those who have no connection takes room as well, and what is not said gives it back.</summary>
    [Fact]
    public void Strangers_keep_no_room()
    {
        var from = new RingDatagramPath(new IPEndPoint(IPAddress.Loopback, 9).Serialize());
        int sent = 0;
        foreach ((byte[] datagram, bool isAnswered) in ((byte[], bool)[])
        [
            ([0xC0, 0, 0, 0, 2, 8, 1, 2, 3, 4, 5, 6, 7, 8, 0, .. new byte[1200]], true),   // another version
            ([0xC0, 0, 0, 0, 2, 8, 1, 2, 3, 4, 5, 6, 7, 8, 0, .. new byte[100]], false),   // and too short
            ([0x40, 1, 2, 3, 4, 5, 6, 7, 8, .. new byte[100]], true),                      // a connection that is over
            ([0x40, 1, 2, 3, 4, 5, 6, 7, 8, .. new byte[10]], false),
            ([0xE0, 0, 0, 0, 1, 8, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0x44, 0, .. new byte[1024]], false), // its handshake
            (new byte[50], false),
        ])
        {
            _endpoint.Take(_port, datagram, from);
            QuicEndpoint.Answer(_port);
            sent += isAnswered ? 1 : 0;
            Assert.Equal((sent, 0), (_port.Sent, _port.Lent));
        }
    }
}
