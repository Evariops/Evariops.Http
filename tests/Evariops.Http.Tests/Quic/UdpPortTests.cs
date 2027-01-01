using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Evariops.Http.Hosting;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.IO.Rings;
using Evariops.IO.Rings.Network;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Quic;

/// <summary>What an endpoint does of a port, whatever carries it: when it answers, and on which thread.</summary>
public sealed class UdpPortTests : IAsyncDisposable
{
    /// <summary>A port whose datagrams a test hands over itself.</summary>
    private sealed class Port : UdpPort
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 * 1024 * 1024, SendBufferSize = 4 * 1024 * 1024 };
        private int _answering; // the thread that does
        private int _here;      // calls, since it began to

        public int Sent, SentHere, MostHere, Largest;

        /// <summary>A ring, for the alarms of the thread that receives.</summary>
        public RingPool? Rings;
        public readonly ConcurrentQueue<(TimeSpan After, RingAlarm Alarm)> Alarms = new();
        public int AskedElsewhere;
        public volatile bool IsIdle; // it takes nothing meanwhile...
        public volatile bool Rests;  // ... from here on: it is done with what it had taken

        public override bool IsRing => Rings is not null;

        public override void Serve(Action<object?> action, object? state)
        {
            try
            {
                _ = Rings!.Run(() =>
                {
                    action(state);
                    return default;
                });
            }
            catch (ObjectDisposedException)
            {
                // The test is over, and a timer of the connection has still rung
            }
        }

        public override RingAlarm? TrySetAlarm(TimeSpan after, Action<object?> action, object? state, RingAlarm? before = null)
        {
            RingAlarm? alarm = Rings is null ? null : SetHere(); // it is its ring that calls
            if (Rings is not null && Volatile.Read(ref _answering) == Environment.CurrentManagedThreadId)
            {
                Rings.Run(() =>
                {
                    alarm = SetHere();
                    return default;
                }).Wait();
            }

            if (alarm is null)
                Interlocked.Increment(ref AskedElsewhere);
            else
                Alarms.Enqueue((after, alarm));
            return alarm;

            RingAlarm? SetHere() => before is not null && before.TrySetAgain(after) ? before : RingAlarm.TrySet(after, action, state);
        }

        public Port() => _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

        public override void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None)
        {
            using (room)
                Send(room.Memory.Span[..length], size, to);
        }

        public override void Send(ReadOnlySpan<byte> datagram, UdpPeer to) => Send(datagram, QuicLink.LeastDatagram, to);

        private void Send(ReadOnlySpan<byte> datagrams, int size, UdpPeer to)
        {
            Assert.InRange(datagrams.Length, 1, MostTogether);
            Assert.InRange(size, QuicLink.LeastDatagram, PathSize.Most);
            Largest = Math.Max(Largest, Math.Min(datagrams.Length, size));
            Interlocked.Increment(ref Sent);
            if (Volatile.Read(ref _answering) == Environment.CurrentManagedThreadId)
                (SentHere, MostHere) = (SentHere + 1, Math.Max(MostHere, ++_here));
            for (; !datagrams.IsEmpty; datagrams = datagrams[Math.Min(datagrams.Length, size)..])
                _socket.SendTo(datagrams[..Math.Min(datagrams.Length, size)], SocketFlags.None, to.Address);
        }

        private byte[] _datagram = new byte[2000];

        protected override IMemoryOwner<byte> KeepAll()
        {
            var kept = new Kept(_datagram);
            _datagram = new byte[2000];
            return kept;
        }

        /// <summary>Hands over what comes, all that waits before anything is answered, until it is stopped.</summary>
        public void Carry(QuicEndpoint endpoint, CancellationToken stops)
        {
            var from = new SocketAddress(AddressFamily.InterNetwork);
            while (!stops.IsCancellationRequested)
            {
                Rests = IsIdle;
                if (Rests || !_socket.Poll(1000, SelectMode.SelectRead))
                    continue;
                while (_socket.Available > 0)
                {
                    endpoint.Take(this, _datagram.AsSpan(0, _socket.ReceiveFrom(_datagram, SocketFlags.None, from)), new RingDatagramPath(from));
                    HasGiven();
                }

                Volatile.Write(ref _answering, Environment.CurrentManagedThreadId);
                _here = 0;
                QuicEndpoint.Answer(this);
                Volatile.Write(ref _answering, 0);
                Assert.Empty(Touched);
            }

            _socket.Dispose();
        }
    }

    /// <summary>Memory that is of no use to anybody once it is given back, and is given back once.</summary>
    private sealed class Kept(byte[] bytes) : IMemoryOwner<byte>
    {
        public int Disposed;

        public Memory<byte> Memory => bytes;

        public void Dispose()
        {
            Assert.Equal(1, Interlocked.Increment(ref Disposed));
            Array.Fill(bytes, (byte)0xDB);
        }
    }

    /// <summary>A port that gives what a test has it give.</summary>
    private sealed class Giver : UdpPort
    {
        public readonly List<Kept> All = [];
        public byte[] Came = [];

        protected override IMemoryOwner<byte> KeepAll()
        {
            var kept = new Kept(Came);
            All.Add(kept);
            Came = new byte[Came.Length];
            return kept;
        }

        public void Gave() => HasGiven();

        public override void Send(UdpRoom room, int length, int size, UdpPeer to, Mark mark = Mark.None) => throw new NotSupportedException();

        public override void Send(ReadOnlySpan<byte> datagram, UdpPeer to) => throw new NotSupportedException();
    }

    /// <summary>What a connection cannot read as it comes stays where it is, as do all those that came with it, until the last of them is read. There is a bound to that, and room again behind it.</summary>
    [Fact]
    public void What_is_not_read_at_once_stays_where_it_came()
    {
        var port = new Giver { Came = [.. Enumerable.Range(0, 250).Select(static i => (byte)i)] };
        byte[] came = port.Came;
        KeptDatagrams first = port.Keep(came.AsSpan(0, 100), out Memory<byte> one)!, last = port.Keep(came.AsSpan(200, 50), out Memory<byte> other)!;
        Assert.Same(first, last);
        Assert.True(Unsafe.AreSame(ref came[0], ref one.Span[0]) && Unsafe.AreSame(ref came[200], ref other.Span[0]));
        Assert.Equal((100, 50), (one.Length, other.Length));
        first.Release();
        port.Gave();
        Assert.Equal(200, other.Span[0]); // another has it still
        last.Release();
        Assert.Equal(1, Assert.Single(port.All).Disposed);

        port.Gave(); // nothing was kept of this one
        Assert.Single(port.All);
        var kept = new List<KeptDatagrams>();
        while (port.Keep(port.Came, out _) is { } next)
        {
            kept.Add(next);
            port.Gave();
        }

        Assert.Equal(256, kept.Count);
        port.Gave();
        kept[7].Release();
        Assert.NotNull(port.Keep(port.Came, out _));
        port.Gave();
        Assert.Null(port.Keep(port.Came, out _));
    }

    private readonly TestIdentity _identity = new();
    private readonly List<Exception> _failures = [];
    private readonly Port _port = new();
    private readonly QuicEndpoint _endpoint;

    public UdpPortTests()
    {
        var context = new ListenerContext(new HttpServerOptions { Backlog = 1 }, null, CancellationToken.None, _failures.Add);
        _endpoint = new QuicEndpoint(new IPEndPoint(IPAddress.Loopback, 0), new TlsOffer(_identity.Exchanges, [_identity.Server], ["h3"u8.ToArray()], UnderTest.Cryptography), context);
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
            exchange.Response.SendStatic("application/octet-stream"u8, large);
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
        Assert.Equal(QuicLink.LeastDatagram, _port.Largest); // which is what this client has room for
    }

    /// <summary>
    /// Another thread that has something sent has a time of its own to keep, and a timer for it: the alarm of the ring stays as it is. Cancelled from there it would lie in the ring until its time, with one more for each piece
    /// that a handler sends.
    /// </summary>
    [Fact]
    public async Task An_alarm_of_the_ring_is_left_to_it()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "There are rings on Linux alone.");
        await using var rings = new RingPool(new RingPoolOptions { Rings = 1 });
        _port.Rings = rings;
        TaskCompletionSource waits = null!, goesOn = null!;
        Router router = new Router().Map(Verb.Get, "/", async exchange =>
        {
            waits.SetResult();
            await goesOn.Task;
            exchange.Response.Start("text/plain"u8, -1);
            await exchange.Response.WriteAsync("first"u8.ToArray());
            await exchange.Response.FlushAsync();
            await exchange.Response.WriteAsync("second"u8.ToArray());
        });
        using var stops = new CancellationTokenSource();
        Task carrying = Task.Factory.StartNew(() => _port.Carry(_endpoint, stops.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        int tries = 1;
        while (!await TriesAsync())
            Assert.InRange(++tries, 1, 20);
        await stops.CancelAsync();
        await carrying;

        // False: it is not the ring that keeps the time of this connection, as when it was busy as that was last looked at. There is nothing to see there
        async Task<bool> TriesAsync()
        {
            waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _port.Alarms.Clear();
            _port.IsIdle = false;
            Task serving = Task.Run(async () =>
            {
                ServerConnection connection = (await _endpoint.AcceptAsync())!;
                await connection.ServeAsync(router, null, isHttp2: false);
                await connection.EndAsync();
            }, TestContext.Current.CancellationToken);
            await using OpenSslQuic client = await OpenSslQuic.ConnectAsync(_port.Address, _identity.CertificateFile);
            await (await client.OpenAsync(isBidirectional: false)).WriteAsync((byte[])[0, .. Frame(Settings)]);
            using OpenSslQuic.Stream stream = await client.OpenAsync();
            await stream.WriteAsync(Block(Request("GET")), ends: true);
            await waits.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // its request has come
            bool isOfRing = await IsSoonAsync(() => _port.Alarms.LastOrDefault().After > TimeSpan.FromSeconds(5)); // nothing is on its way any more: what is left is the time after which a client is gone
            _port.IsIdle = true;
            Assert.True(await IsSoonAsync(() => _port.Rests, 2000));
            await Task.Delay(20, TestContext.Current.CancellationToken); // nor is anybody else at it
            isOfRing &= _port.Alarms.LastOrDefault().After > TimeSpan.FromSeconds(5);

            int asked = Volatile.Read(ref _port.AskedElsewhere);
            RingAlarm? alarm = _port.Alarms.LastOrDefault().Alarm;
            goesOn.SetResult();
            if (isOfRing)
            {
                Assert.True(await IsSoonAsync(() => Volatile.Read(ref _port.AskedElsewhere) > asked, 2000));
                await Task.Delay(20, TestContext.Current.CancellationToken); // what would be done with it follows at once
                bool isThere = alarm!.Cancel();
                Assert.True(isThere || _port.Alarms.Last().Alarm != alarm); // the ring may have set another in its place since: the timer of that thread has it look after a while
            }

            _port.IsIdle = false;
            Assert.Equal("firstsecond"u8.ToArray(), BodyOf(Read(await stream.ReadAllAsync())));
            client.Close(0x100);
            await serving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            return isOfRing;
        }

        static async Task<bool> IsSoonAsync(Func<bool> isSo, int most = 60)
        {
            for (int i = 0; i < most && !isSo(); i++)
                await Task.Delay(5, TestContext.Current.CancellationToken);
            return isSo();
        }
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

    /// <summary>Those who have no connection are answered by one datagram, or by none.</summary>
    [Fact]
    public void Strangers_have_one_answer_or_none()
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
            Assert.Equal(sent, _port.Sent);
        }
    }
}
