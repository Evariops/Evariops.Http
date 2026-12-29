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
        SocketReceiveFromResult came = await Stranger.ReceiveFromAsync(new byte[2000], new IPEndPoint(IPAddress.Any, 0), Cancelled);
        Assert.Equal(there, came.RemoteEndPoint);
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
            exchange.Respond("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            ReadOnlySequence<byte> body = await exchange.ReadWholeAsync(10_000_000);
            exchange.Respond("text/plain"u8, body);
        });
    private readonly Socket _stranger = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly TaskCompletionSource<int> _knownAtTheEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private QuicEndpoint? _endpoint;

    protected QuicEndpointTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || RingTransport.IsAvailable(), "io_uring is not available here.");
        _rings = transport == HttpTransport.Rings ? new RingTransport(new RingTransportOptions { Failed = _failures.Add }) : null;
    }

    protected Socket Stranger => _stranger;

    protected static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private protected QuicEndpoint Listen(int backlog = 512, IPAddress? address = null)
    {
        var context = new ListenerContext(new HttpServerOptions { Backlog = backlog }, _rings, _stopping.Token, _failures.Add);
        _endpoint = new QuicEndpoint(new IPEndPoint(address ?? IPAddress.Loopback, 0), new TlsOffer([_identity.Server], ["h3"u8.ToArray()]), context);
        _ = ServeAsync(_endpoint);
        _stranger.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return _endpoint;
    }

    private async Task ServeAsync(QuicEndpoint endpoint)
    {
        while (await endpoint.AcceptAsync() is { } connection)
        {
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
        const int Count = 20, Udp = 17, UdpSegment = 103;
        Listen();
        var sent = new byte[(Count - 1) * size + last];
        for (int i = 0; i < Count; i++)
            (sent[i * size], sent[i * size + 1]) = (0x40, (byte)i); // each for a connection that is not known, which it is told
        _stranger.SetRawSocketOption(Udp, UdpSegment, BitConverter.GetBytes(size));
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
        for (int i = 0; i < 1000; i++)
            await _stranger.SendToAsync(Hello((byte)i, token: new byte[i % 60]), _endpoint!.Address, Cancelled);
        Assert.Equal(Backlog, _endpoint!.Known);

        // One that brings back what it was given gets in, and so does OpenSSL, to its last byte
        byte[] token = retry[19..^16];
        await _stranger.SendToAsync(Hello(101, token: token), _endpoint.Address, Cancelled);
        for (int i = 0; i < 500 && _endpoint.Known == Backlog; i++)
            await Task.Delay(1, Cancelled);
        Assert.Equal(Backlog + 1, _endpoint.Known);
        await using OpenSslQuic client = await ConnectAsync();
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));

        // There is an end to it, whoever they are
        for (int i = 0; i < 2 * 16 * Backlog; i++)
            await _stranger.SendToAsync(Hello((byte)i, token: token, length: 1200 + i / 256), _endpoint.Address, Cancelled);
        await Task.Delay(100, Cancelled);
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

    /// <summary>9: a client does not move, and nobody takes its place from another address with a packet of its own.</summary>
    [Fact]
    public async Task A_connection_stays_where_it_is()
    {
        Listen();
        using var relay = new UdpRelay(_endpoint!.Address);
        await using OpenSslQuic client = await ConnectAsync(relay.Address);
        Assert.Equal("root"u8.ToArray(), await AskAsync(client));
        relay.Move();
        Task<byte[]> answer = AskAsync(client);
        await Task.Delay(200, Cancelled);
        Assert.False(answer.IsCompleted);
        Assert.Equal(1, _endpoint.Known);
        client.Close(0);
        await Assert.ThrowsAnyAsync<IOException>(() => answer);
    }

    /// <summary>An address is one endpoint's until that is disposed, and free from then on.</summary>
    [Fact]
    public async Task An_endpoint_that_is_disposed_leaves_its_address()
    {
        for (int i = 0; i < 5; i++)
        {
            var context = new ListenerContext(new HttpServerOptions(), _rings, _stopping.Token, _failures.Add);
            var offer = new TlsOffer([_identity.Server], ["h3"u8.ToArray()]);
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
