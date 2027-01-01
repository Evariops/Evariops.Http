using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Evariops.Http.Hosting;
using Evariops.Http.Quic;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;
using Evariops.IO.Rings.Network;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Quic;

[SupportedOSPlatform("linux")]
public sealed class QuicEndpointOnRingsTests() : QuicEndpointTests(HttpTransport.Rings)
{
    /// <summary>On a machine that has several addresses, a client hears from the one that it speaks to: any other is a stranger's to it.</summary>
    [Theory]
    [InlineData("0.0.0.0", "127.0.0.1")]
    [InlineData("0.0.0.0", "127.0.0.2")]
    [InlineData("::", "127.0.0.3")]
    public async Task A_client_is_answered_from_where_it_asks(string bound, string asked)
    {
        QuicEndpoint endpoint = Listen(address: IPAddress.Parse(bound));
        var there = new IPEndPoint(IPAddress.Parse(asked), endpoint.Address.Port);
        using var relay = new UdpRelay(there);
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        var body = new byte[300_000];
        Assert.Equal(body, await AskAsync(client, body));
        Assert.Equal(there, Assert.Single(relay.Heard).Key);

        // And who has no connection
        await Stranger.SendToAsync(Hello(1, version: 2), there, Cancelled);
        EndPoint from;
        do
        {
            from = (await Stranger.ReceiveFromAsync(new byte[2000], new IPEndPoint(IPAddress.Any, 0), Cancelled)).RemoteEndPoint;
        }
        while (((IPEndPoint)from).Port != there.Port); // the server of another test may answer late who had this port before

        Assert.Equal(there, from);
    }

    /// <summary>
    /// RFC 9000, 13.4: what routers say of the client's datagrams is counted, and the server's say that they may be marked. OpenSSL tells nothing of that, and they say so no
    /// more once it has acknowledged some.
    /// </summary>
    [Fact]
    public async Task Marks_go_both_ways()
    {
        QuicEndpoint endpoint = Listen();
        await using var relay = new RingRelay(endpoint.Address);
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        var body = new byte[300_000];
        await AskAsync(client, new byte[1]); // from then on, the server has it
        foreach ((RingDatagramMark mark, Func<MarksTold, long> count) in ((RingDatagramMark, Func<MarksTold, long>)[])
            [(RingDatagramMark.Capable, static m => m.Capable), (RingDatagramMark.Capable1, static m => m.Capable1), (RingDatagramMark.Congested, static m => m.Congested)])
        {
            relay.Says = mark;
            MarksTold before = Served!.Marked;
            Assert.Equal(body, await AskAsync(client, body));
            Assert.InRange(count(Served.Marked) - count(before), 250, 2000);
        }

        relay.Says = RingDatagramMark.None;
        MarksTold last = Served!.Marked;
        relay.Said.TryPeek(out RingDatagramMark first);
        Assert.Equal(RingDatagramMark.Capable, first);
        relay.Said.Clear();
        Assert.Equal(body, await AskAsync(client, body));
        Assert.InRange(Served.Marked.Capable + Served.Marked.Capable1 + Served.Marked.Congested, last.Capable + last.Capable1 + last.Congested, last.Capable + last.Capable1 + last.Congested + 100); // what was on its way: of several hundreds, it has all but the last before it has the response
        Assert.All(relay.Said, static mark => Assert.Equal(RingDatagramMark.None, mark));

        // It is tried again where the client goes, on ten packets and no more, though many more leave at once
        relay.Said.Clear();
        await relay.MoveAsync();
        for (int i = 0; i < 2; i++) // the first time, all of it may leave before the client has shown that it is there
            Assert.Equal(body, await AskAsync(client, body));
        Assert.InRange(relay.Said.Count(static mark => mark == RingDatagramMark.Capable), 1, 10);
        Assert.InRange(relay.Said.Count, 500, 4000);
    }
}

/// <summary>Stands between one client and the server, and says of their datagrams what a router would.</summary>
[SupportedOSPlatform("linux")]
internal sealed class RingRelay : IRingDatagramReceiver, IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 * 1024 * 1024, SendBufferSize = 4 * 1024 * 1024 };
    private readonly List<IRingDatagramEndpoint> _endpoints = [];
    private readonly RingDatagramPath _server;
    private volatile TaskCompletionSource<RingDatagramPort> _port = new();
    private SocketAddress? _client;

    public RingRelay(IPEndPoint server)
    {
        _server = new RingDatagramPath(server.Serialize());
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _ = MoveAsync();
        _ = CarryAsync();
    }

    /// <summary>The server sees the client at another address from now on.</summary>
    public Task MoveAsync()
    {
        var port = new TaskCompletionSource<RingDatagramPort>(TaskCreationOptions.RunContinuationsAsynchronously);
        _port = port;
        IRingDatagramEndpoint endpoint = new RingTransport().Bind(new IPEndPoint(IPAddress.Loopback, 0), this);
        _endpoints.Add(endpoint);
        _socket.SendTo(new byte[1], endpoint.Address); // which tells the port
        return port.Task;
    }

    public IPEndPoint Address => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>What it says of the client's.</summary>
    public RingDatagramMark Says { get; set; }

    /// <summary>What the server's say.</summary>
    public ConcurrentQueue<RingDatagramMark> Said { get; } = new();

    private async Task CarryAsync()
    {
        var from = new SocketAddress(AddressFamily.InterNetwork);
        var datagram = new byte[65_535];
        while (true)
        {
            RingDatagramPort port = await _port.Task;
            int length;
            try
            {
                length = await _socket.ReceiveFromAsync(datagram, SocketFlags.None, from);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return;
            }

            _client = from;
            port.Send(datagram.AsSpan(0, length), 65_000, _server, Says);
        }
    }

    void IRingDatagramReceiver.Receive(RingDatagramPort port, Span<byte> datagrams, int size, RingDatagramMark mark, in RingDatagramPath from)
    {
        if (size == 1)
        {
            _port.TrySetResult(port);
            return;
        }

        for (; !datagrams.IsEmpty; datagrams = datagrams[Math.Min(size, datagrams.Length)..])
        {
            Said.Enqueue(mark);
            _socket.SendTo(datagrams[..Math.Min(size, datagrams.Length)], SocketFlags.None, _client!);
        }
    }

    void IRingDatagramReceiver.EndReceive(RingDatagramPort port)
    {
    }

    public async ValueTask DisposeAsync()
    {
        _socket.Dispose();
        foreach (IRingDatagramEndpoint endpoint in _endpoints)
            await endpoint.DisposeAsync();
    }
}

public sealed class QuicEndpointOnSocketsTests() : QuicEndpointTests(HttpTransport.Sockets);

/// <summary>An endpoint of UDP: what it does with datagrams that are nobody's, and whom it knows and for how long.</summary>
public abstract class QuicEndpointTests : IAsyncDisposable
{
    private readonly RingTransport? _rings;
    private readonly TestIdentity _identity = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Exception> _failures = [];
    private readonly Router _router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(10_000_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Send("text/plain"u8, body);
        });
    private readonly Socket _stranger = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly TaskCompletionSource<int> _knownAtTheEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private QuicEndpoint? _endpoint;

    protected QuicEndpointTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _rings = Here.HasRings && transport == HttpTransport.Rings ? new RingTransport(new RingTransportOptions { Failed = _failures.Add }) : null;
    }

    protected Socket Stranger => _stranger;

    /// <summary>The last connection.</summary>
    private protected QuicConnection? Served { get; private set; }

    protected static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private protected QuicEndpoint Listen(int backlog = 512, IPAddress? address = null)
    {
        var context = new ListenerContext(new HttpServerOptions { Backlog = backlog }, _rings, _stopping.Token, _failures.Add);
        _endpoint = new QuicEndpoint(new IPEndPoint(address ?? IPAddress.Loopback, 0), new TlsOffer(_identity.Exchanges, [_identity.Server], ["h3"u8.ToArray()], UnderTest.Cryptography), context);
        _ = ServeAsync(_endpoint);
        _stranger.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return _endpoint;
    }

    private async Task ServeAsync(QuicEndpoint endpoint)
    {
        while (await endpoint.AcceptAsync() is { } connection)
        {
            Served = (QuicConnection)connection;
            _ = Task.Run(async () =>
            {
                await connection.ServeAsync(_router, null, isHttp2: false);
                await connection.EndAsync();
                _knownAtTheEnd.TrySetResult(endpoint.Known);
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stranger.Dispose();
        if (_endpoint is not null)
            await _endpoint.DisposeAsync();
        _stopping.Dispose();
        _identity.Dispose();
        Assert.Empty(_failures);
    }

    private protected async Task<OpenSslQuic> ConnectAsync(IPEndPoint? address = null)
    {
        OpenSslQuic client = await OpenSslQuic.ConnectAsync(address ?? _endpoint!.Address, _identity.CertificateFile);
        await (await client.OpenAsync(isBidirectional: false)).WriteAsync((byte[])[0, .. Frame(Settings)]);
        return client;
    }

    private protected static async Task<byte[]> AskAsync(OpenSslQuic client, byte[]? body = null)
    {
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync((byte[])[.. Block(Request(body is null ? "GET" : "POST")), .. body is null ? [] : Frame(Data, body)], ends: true);
        return BodyOf(Read(await stream.ReadAllAsync()));
    }

    private async Task<byte[]?> AnswerAsync(byte[] datagram, int milliseconds = 5000)
    {
        await _stranger.SendToAsync(datagram, _endpoint!.Address, Cancelled);
        var answer = new byte[2000];
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        late.CancelAfter(milliseconds);
        try
        {
            return answer[..await _stranger.ReceiveAsync(answer, late.Token)];
        }
        catch (OperationCanceledException) when (!Cancelled.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>A packet that would begin a connection, and holds nothing that can be read.</summary>
    protected static byte[] Hello(byte name, uint version = 1, byte[]? token = null, int length = 1200, int nameLength = 8)
    {
        token ??= [];
        byte[] names = [(byte)nameLength, .. ((byte[])[name, 2, 3, 4, 5, 6, 7, 8]).AsSpan(0, nameLength), 4, 9, 9, 9, 9];
        byte[] header = [0xC3, (byte)(version >> 24), (byte)(version >> 16), (byte)(version >> 8), (byte)version, .. names, .. Number(token.Length), .. token];
        int rest = length - header.Length - 2;
        return [.. header, (byte)(0x40 | (rest >> 8)), (byte)rest, .. new byte[rest]];
    }

    // ---- What is nobody's --------------------------------------------------------------------------------------------

    /// <summary>RFC 9000, 6: a client of another version is told which there are, unless it sends so little that it may be somebody else who makes it say so.</summary>
    [Fact]
    public async Task A_client_of_another_version_is_told_ours()
    {
        Listen();
        byte[] answer = (await AnswerAsync(Hello(1, version: 0x6B3343CF)))!;
        Assert.Equal([0, 0, 0, 0, 4, 9, 9, 9, 9, 8, 1, 2, 3, 4, 5, 6, 7, 8], answer[1..19]);
        Assert.Equal([0, 0, 0, 1], answer[^4..]);
        Assert.Null(await AnswerAsync(Hello(1, version: 0x6B3343CF)[..1199], 200));
        Assert.Equal(0, _endpoint!.Known);
    }

    /// <summary>RFC 9000, 10.3: who goes on with a connection that is not known is told that it is over, by the bytes that it was given with its name.</summary>
    [Fact]
    public async Task A_connection_that_is_not_known_is_over()
    {
        Listen();
        byte[] packet = [0x40, 1, 2, 3, 4, 5, 6, 7, 8, .. new byte[91]];
        byte[] first = (await AnswerAsync(packet))!, second = (await AnswerAsync(packet))!;
        Assert.InRange(first.Length, 21, 99); // shorter than what it answers
        Assert.Equal(0x40, first[0] & 0xC0);
        Assert.Equal(first[^16..], second[^16..]);
        Assert.NotEqual(first[..^16], second[..^16]);
        packet[1] = 9;
        Assert.NotEqual(first[^16..], (await AnswerAsync(packet))![^16..]);
        Assert.Null(await AnswerAsync(packet[..21], 200));
    }

    /// <summary>What a client sends by one call may come by one as well, side by side: each datagram is taken for itself, and the last may be shorter.</summary>
    [Theory]
    [InlineData(100, 100)]
    [InlineData(100, 60)]
    public async Task Datagrams_that_come_together_are_several(int size, int last)
    {
        const int Count = 20, Udp = 17;
        Listen();
        var sent = new byte[(Count - 1) * size + last];
        for (int i = 0; i < Count; i++)
            (sent[i * size], sent[i * size + 1]) = (0x40, (byte)i); // each for a connection that is not known, which it is told
        _stranger.SetRawSocketOption(Udp, OperatingSystem.IsWindows() ? 2 : 103, BitConverter.GetBytes(size));
        await _stranger.SendToAsync(sent, _endpoint!.Address, Cancelled);
        var tokens = new HashSet<string>();
        for (int i = 0; i < Count; i++)
        {
            var answer = new byte[2000];
            int length = await _stranger.ReceiveAsync(answer, Cancelled);
            Assert.InRange(length, 21, size - 1);
            tokens.Add(Convert.ToHexString(answer.AsSpan(length - 16, 16)));
        }

        Assert.Equal(Count, tokens.Count);
    }

    [Fact]
    public async Task What_is_no_packet_is_dropped()
    {
        Listen();
        var random = new Random(1);
        for (int i = 0; i < 3000; i++)
        {
            var datagram = new byte[random.Next(1, 1400)];
            random.NextBytes(datagram);
            if (random.Next(2) == 0 && datagram.Length > 20)
                (datagram[0], datagram[1], datagram[2], datagram[3], datagram[4], datagram[5]) = ((byte)(datagram[0] | 0xC0), 0, 0, 0, 1, (byte)random.Next(21));
            await _stranger.SendToAsync(datagram, _endpoint!.Address, Cancelled);
        }

        await using OpenSslQuic client = await ConnectAsync();
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));
    }

    // ---- Who is there -------------------------------------------------------------------------------------------------

    /// <summary>8.1.2: with many handshakes under way, a client has to show that it is at its address. It does so without being asked by anybody.</summary>
    [Fact]
    public async Task In_a_crowd_a_client_has_to_show_itself()
    {
        const int Backlog = 8;
        Listen(Backlog);
        for (byte i = 0; i < Backlog; i++)
            await _stranger.SendToAsync(Hello(i), _endpoint!.Address, Cancelled); // which will not go on
        for (int i = 0; i < 500 && _endpoint!.Known < Backlog; i++)
            await Task.Delay(1, Cancelled);
        byte[] retry = (await AnswerAsync(Hello(100)))!;
        Assert.Equal(0xF0, retry[0] & 0xF0);
        Assert.Equal([0, 0, 0, 1, 4, 9, 9, 9, 9, 8], retry[1..11]);
        byte[] other = (await AnswerAsync(Hello(100)))!;
        Assert.NotEqual(retry[11..19], other[11..19]); // the name that it is to begin again with: chance (RFC 9001, 5.8), or it would have the same keys each time
        for (int i = 0; i < 1000; i++)
            await _stranger.SendToAsync(Hello((byte)i, token: new byte[i % 60]), _endpoint!.Address, Cancelled);
        Assert.Equal(Backlog, _endpoint!.Known);

        // One that brings back what it was given gets in, and so does OpenSSL, to its last byte
        byte[] token = retry[19..^16];
        for (int i = 0; i < 500 && _endpoint.Known == Backlog; i++)
        {
            if (i % 50 == 0)
                await _stranger.SendToAsync(Hello(101, token: token), _endpoint.Address, Cancelled); // again, as a client does: after so many others, one may be lost
            await Task.Delay(5, Cancelled);
        }

        Assert.Equal(Backlog + 1, _endpoint.Known);
        await using OpenSslQuic client = await ConnectAsync();
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));

        // There is an end to it, whoever they are
        for (int i = 0; i < 2 * 16 * Backlog; i++)
            await _stranger.SendToAsync(Hello((byte)i, token: token, length: 1200 + i / 256), _endpoint.Address, Cancelled);
        for (int i = 0; i < 2000 && _endpoint.Known < 16 * Backlog; i++)
            await Task.Delay(5, Cancelled);
        await Task.Delay(100, Cancelled); // for more of them to come, which begin nothing
        Assert.InRange(_endpoint.Known, 16 * Backlog, 16 * Backlog + 1);
    }

    /// <summary>14.1 and 7.2: a hello is of a whole datagram, and names the server by eight bytes at least. Nothing is begun for another.</summary>
    [Fact]
    public async Task A_hello_that_is_too_small_begins_nothing()
    {
        Listen();
        Assert.Null(await AnswerAsync(Hello(1, length: 1199), 100));
        Assert.Null(await AnswerAsync(Hello(1, nameLength: 7), 100));
        Assert.Equal(0, _endpoint!.Known);
    }

    /// <summary>A handshake that is over makes room for another, whether it went well or not.</summary>
    [Fact]
    public async Task Handshakes_that_are_over_do_not_count()
    {
        Listen(backlog: 3);
        for (int i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<IOException>(() => OpenSslQuic.ConnectAsync(_endpoint!.Address, _identity.CertificateFile, "X25519"));
            await using OpenSslQuic client = await ConnectAsync();
            Assert.Equal("root"u8.ToArray(), await AskAsync(client));
        }

        int before = _endpoint!.Known;
        Assert.Null(await AnswerAsync(Hello(1), 100)); // and not that it is to show itself
        Assert.InRange(_endpoint.Known, 1, before + 1);
    }

    [Fact]
    public void What_shows_a_client_is_of_its_address_and_of_now()
    {
        byte[] here = Serialize(IPAddress.Loopback, 1000), there = Serialize(IPAddress.Loopback, 1001), far = Serialize(IPAddress.IPv6Loopback, 1000);
        static byte[] Serialize(IPAddress address, int port) => new RingDatagramPath(new IPEndPoint(address, port).Serialize()).Remote.ToArray();
        EndpointSecrets secrets = new(), others = new();
        byte[] name = [1, 2, 3, 4, 5, 6, 7, 8, 9], token = new byte[EndpointSecrets.TokenLength(name)];
        secrets.WriteToken(token, name, here, now: 1_000_000);
        Assert.True(secrets.TryReadToken(token, here, 10_000_000, out ReadOnlySpan<byte> read) && read.SequenceEqual(name));
        Assert.False(secrets.TryReadToken(token, here, 11_000_001, out _));
        Assert.False(secrets.TryReadToken(token, there, 1_000_000, out _));
        Assert.False(secrets.TryReadToken(token, far, 1_000_000, out _));
        Assert.False(others.TryReadToken(token, here, 1_000_000, out _));
        for (int i = 0; i < token.Length; i++)
        {
            token[i] ^= 1;
            Assert.False(secrets.TryReadToken(token, here, 1_000_000, out _));
            token[i] ^= 1;
        }

        Assert.All((int[])[0, 1, 24, 100], length => Assert.False(secrets.TryReadToken(new byte[length], here, 0, out _)));
        Assert.Equal(secrets.NameOf(name, here), secrets.NameOf(name, here));
        Assert.Equal(5, new HashSet<ulong> { secrets.NameOf(name, here), secrets.NameOf(name, there), secrets.NameOf(name, far), others.NameOf(name, here), secrets.NameOf(name.AsSpan(1), here) }.Count);
    }

    // ---- For how long it is known ---------------------------------------------------------------------------------------

    /// <summary>A connection that is over is known for a moment more, for its client to be told again, and then no more.</summary>
    [Fact]
    public async Task A_connection_that_is_over_is_forgotten()
    {
        Listen();
        for (int i = 0; i < 5; i++)
        {
            await using OpenSslQuic client = await ConnectAsync();
            Assert.Equal("root"u8.ToArray(), await AskAsync(client));
            Assert.InRange(_endpoint!.Known, 1, i + 1);
            client.Close(0x100);
            Assert.InRange(await _knownAtTheEnd.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancelled), 1, i + 1); // the server has done with the first before that
        }

        for (int i = 0; i < 1000 && _endpoint!.Known > 0; i++)
            await Task.Delay(5, Cancelled);
        Assert.Equal(0, _endpoint!.Known);
    }

    /// <summary>RFC 9000, 9.3: the router of a client may give it another port at any time, or the client go from one network to another. Its connection goes on.</summary>
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.9")]
    public async Task A_connection_follows_its_client(string address)
    {
        Listen();
        using var relay = new UdpRelay(_endpoint!.Address);
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        var body = new byte[1_000_000];
        new Random(1).NextBytes(body);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(body, await AskAsync(client, body));
            Task<byte[]> answer = AskAsync(client, body);
            await Task.Delay(i, Cancelled);
            relay.Move(IPAddress.Parse(address)); // meanwhile
            Assert.Equal("root"u8.ToArray(), await AskAsync(client)); // it may have had nothing more to say, and is heard from where it is as soon as it has
            Assert.Equal(body, await answer);
        }

        Assert.Equal(1, _endpoint.Known);
    }

    /// <summary>
    /// The client has said all that it had to, and the answer goes where it is no more: nobody knows that before it says something, and it gets the rest at once then, however long the server has
    /// asked in vain. OpenSSL by itself does so after 15 seconds.
    /// </summary>
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.9")]
    public async Task A_client_that_was_silent_elsewhere_gets_the_rest(string address)
    {
        var mayAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = new byte[300_000];
        new Random(1).NextBytes(body);
        _router.Map(Verb.Put, "/", async exchange =>
        {
            await mayAnswer.Task;
            exchange.Response.Send("text/plain"u8, body);
        });
        Listen();
        using var relay = new UdpRelay(_endpoint!.Address);
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        using OpenSslQuic.Stream stream = await client.OpenAsync();
        await stream.WriteAsync(Block(Request("PUT")), ends: true);
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));
        Task<byte[]> answer = stream.ReadAllAsync();
        await Task.Delay(200, Cancelled); // each has what the other has said, and knows it

        relay.LoseAnswers();
        mayAnswer.SetResult();
        await Task.Delay(500, Cancelled);
        relay.Move(IPAddress.Parse(address));
        await Task.Delay(500, Cancelled); // it has nothing yet, unless the machine is so busy that the client had something left to say
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));
        Assert.Equal(body, BodyOf(Read(await answer.WaitAsync(TimeSpan.FromSeconds(5), Cancelled))));
        Assert.Equal(1, _endpoint.Known);
    }

    /// <summary>
    /// 9: nobody goes elsewhere before the handshake is over, but a router asks nobody. The client has heard nothing, and says its hello again from where it is: it gets a connection
    /// there, and the first one is given up.
    /// </summary>
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.9")]
    public async Task A_client_that_goes_elsewhere_during_its_handshake_gets_another_connection(string address)
    {
        Listen();
        using var relay = new UdpRelay(_endpoint!.Address) { MovesOnceAnswered = IPAddress.Parse(address) };
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        Assert.Null(relay.MovesOnceAnswered);
        var body = new byte[100_000];
        Assert.Equal(body, await AskAsync(client, body));
        Assert.Equal(2, _endpoint.Known);
    }

    /// <summary>An address is one endpoint's until that is disposed, and free from then on.</summary>
    [Fact]
    public async Task An_endpoint_that_is_disposed_leaves_its_address()
    {
        for (int i = 0; i < 5; i++)
        {
            var context = new ListenerContext(new HttpServerOptions(), _rings, _stopping.Token, _failures.Add);
            var offer = new TlsOffer(_identity.Exchanges, [_identity.Server], ["h3"u8.ToArray()], UnderTest.Cryptography);
            var first = new QuicEndpoint(new IPEndPoint(IPAddress.Loopback, 0), offer, context);
            Assert.Equal(SocketError.AddressAlreadyInUse, Assert.Throws<SocketException>(() => new QuicEndpoint(first.Address, offer, context)).SocketErrorCode);
            await first.DisposeAsync();
            await new QuicEndpoint(first.Address, offer, context).DisposeAsync();
        }
    }

    // ---- What goes through ------------------------------------------------------------------------------------------------

    /// <summary>One datagram in twenty is lost for good, both ways, between two that have nothing in common but the RFC.</summary>
    [Fact]
    public async Task Bodies_go_through_a_bad_network()
    {
        Listen();
        using var relay = new UdpRelay(_endpoint!.Address) { Lost = 0.05 };
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        var body = new byte[500_000];
        new Random(1).NextBytes(body);
        Assert.Equal(body, await AskAsync(client, body));
        Assert.InRange(relay.Carried, 850, 10_000);
    }
}
