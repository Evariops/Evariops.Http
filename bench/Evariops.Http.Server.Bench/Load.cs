using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Evariops.Http.Tests.Quic;

namespace Evariops.Http.Server.Bench;

/// <summary>Asks one server after the other for the same, each as fast as it answers, and tells for how long that kept its core busy.</summary>
internal static class Load
{
    public const string NoTls = "no-tls";

    private const int WarmTurns = 8, Turns = 5, MostTurns = 24;
    private const double Steady = 0.03;
    private static readonly TimeSpan s_turn = TimeSpan.FromMilliseconds(400);

    private sealed record Server(string Name, int Process, int[] Ports);

    public static int Run(string name, string[] told)
    {
        Scenario scenario = Scenario.All.Single(s => s.Name == name);
        List<Server> servers = [.. told.Select(static t => t.Split(',')).Select(static t => new Server(t[0], int.Parse(t[1]), [.. t[2..].Select(int.Parse)]))];
        if (name is not ("small" or "large" or "connect"))
            servers.RemoveAll(static s => s.Name == NoTls);
        List<(double Microseconds, double Rate)>[] turns = [.. servers.Select(static _ => new List<(double, double)>())];
        IClient[][] clients = [.. servers.Select(s => (IClient[])[.. Enumerable.Range(0, scenario.Clients).Select(_ => NewClient(name, s))])];
        Warm(servers, clients);
        int cpu = Cores.Server;
        foreach (Server server in servers)
            Cores.Move(server.Process, [cpu]);
        // In turns, so that what else the machine does is for all; and until each is as it was, for .NET still compiles
        for (int turn = 0; turn < MostTurns && !turns.All(IsSteady); turn++)
        {
            for (int i = 0; i < servers.Count; i++)
                turns[i].Add(Turn(clients[i], cpu));
        }

        for (int i = 0; i < servers.Count; i++)
        {
            (double microseconds, double rate) = turns[i].TakeLast(Turns).OrderBy(static t => t.Microseconds).ElementAt(Turns / 2);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{servers[i].Name}\t{microseconds}\t{rate}\t{(IsSteady(turns[i]) ? "" : "?")}"));
        }

        return 0;
    }

    private static bool IsSteady(List<(double Microseconds, double Rate)> turns)
    {
        double[] last = [.. turns.TakeLast(Turns).Select(static t => t.Microseconds)];
        return last.Length == Turns && last.Max() - last.Min() < Steady * last.Min();
    }

    private static IClient NewClient(string scenario, Server server) => scenario switch
    {
        "small" => new KeptClient(server.Name == NoTls ? server.Ports[0] : server.Ports[1], server.Name != NoTls, "/small"),
        "large" => new KeptClient(server.Name == NoTls ? server.Ports[0] : server.Ports[1], server.Name != NoTls, "/large"),
        "connect" => new NewClientEachTime(server.Name == NoTls ? server.Ports[0] : server.Ports[1], server.Name != NoTls, resumes: false),
        "resume" => new NewClientEachTime(server.Ports[1], isSecure: true, resumes: true),
        "strict" => new NewClientEachTime(server.Ports[2], isSecure: true, resumes: false),
        _ => new Http3Client(server.Ports[3]),
    };

    /// <summary>
    /// .NET compiles what is called often, twice, for seconds, and beside what it serves: on the one core that is measured, that would be counted, and never end. Each server has cores of its own until
    /// then, all at the same time.
    /// </summary>
    private static void Warm(List<Server> servers, IClient[][] clients)
    {
        for (int i = 0; i < servers.Count; i++)
            Cores.Move(servers[i].Process, Cores.ToWarm(i));
        Parallel.For(0, servers.Count, new ParallelOptions { MaxDegreeOfParallelism = servers.Count }, i =>
        {
            for (int turn = 0; turn < WarmTurns; turn++)
                Turn(clients[i], Cores.Server);
        });
    }

    /// <summary>All ask until the time is over, and wait for what they asked last: nothing is under way when the core is looked at.</summary>
    private static (double Microseconds, double Rate) Turn(IClient[] clients, int cpu)
    {
        long done = 0;
        bool isOver = false;
        Exception? failure = null;
        using var start = new Barrier(clients.Length + 1);
        Thread[] threads = [.. clients.Select(client => new Thread(() =>
        {
            long mine = 0;
            start.SignalAndWait();
            try
            {
                for (; !Volatile.Read(ref isOver); mine++)
                    client.Ask();
            }
            catch (Exception e)
            {
                failure = e;
            }

            Interlocked.Add(ref done, mine);
        }))];
        foreach (Thread thread in threads)
            thread.Start();
        TimeSpan idle = Idle(cpu);
        long since = Stopwatch.GetTimestamp();
        start.SignalAndWait();
        Thread.Sleep(s_turn);
        Volatile.Write(ref isOver, true);
        foreach (Thread thread in threads)
            thread.Join();
        TimeSpan took = Stopwatch.GetElapsedTime(since);
        if (failure is not null)
            throw new InvalidOperationException("A client fails.", failure);
        return ((took - (Idle(cpu) - idle)).TotalMicroseconds / done, done / took.TotalSeconds);
    }

    /// <summary>
    /// How long a core had nothing to do. What it does is the server's, for nothing else is put there, and it is more than what the process is said to take: a quarter of it is the network of the
    /// kernel, that interrupts whoever runs.
    /// </summary>
    private static TimeSpan Idle(int cpu)
    {
        const int Idle = 4, Waiting = 5, PerSecond = 100;
        string[] fields = File.ReadLines("/proc/stat").Single(l => l.StartsWith($"cpu{cpu} ", StringComparison.Ordinal)).Split(' ');
        return TimeSpan.FromSeconds((double)(long.Parse(fields[Idle], CultureInfo.InvariantCulture) + long.Parse(fields[Waiting], CultureInfo.InvariantCulture)) / PerSecond);
    }
}

internal interface IClient
{
    /// <summary>One request, and all of its response.</summary>
    void Ask();
}

/// <summary>One connection, and a request after the other.</summary>
internal sealed class KeptClient : IClient
{
    private readonly Stream _stream;
    private readonly byte[] _request, _response;

    public KeptClient(int port, bool isSecure, string path)
    {
        _stream = Wire.Connect(port, isSecure, resumes: false);
        _request = Wire.Request(path, isLast: false);
        _stream.Write(_request);
        var first = new byte[128 * 1024];
        int length = _stream.ReadAtLeast(first, 1), end;
        while ((end = first.AsSpan(0, length).IndexOf("\r\n\r\n"u8)) < 0)
            length += _stream.ReadAtLeast(first.AsSpan(length), 1);
        string head = Encoding.ASCII.GetString(first, 0, end);
        if (!head.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal))
            throw new InvalidOperationException(head);
        string body = head.Split("\r\n").Single(static l => l.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase));
        _response = new byte[end + 4 + int.Parse(body.AsSpan("content-length:".Length), CultureInfo.InvariantCulture)]; // that of the others too
        _stream.ReadExactly(first, length, _response.Length - length);
    }

    public void Ask()
    {
        _stream.Write(_request);
        _stream.ReadExactly(_response);
        if (!_response.AsSpan().StartsWith("HTTP/1.1 200 "u8))
            throw new InvalidOperationException("A response is not where it should be.");
    }
}

/// <summary>A connection for each request, that the server ends.</summary>
internal sealed class NewClientEachTime(int port, bool isSecure, bool resumes) : IClient
{
    private static readonly byte[] s_request = Wire.Request("/small", isLast: true);
    private readonly byte[] _response = new byte[4096];

    public void Ask()
    {
        using Stream stream = Wire.Connect(port, isSecure, resumes);
        stream.Write(s_request);
        int length = 0;
        for (int count; (count = stream.Read(_response, length, _response.Length - length)) > 0;)
            length += count;
        if (!_response.AsSpan(0, length).StartsWith("HTTP/1.1 200 "u8) || !_response.AsSpan(0, length).EndsWith("Hello, World!"u8))
            throw new InvalidOperationException("A response is not whole.");
    }
}

/// <summary>A connection of QUIC, by OpenSSL, and another before the client of the tests loses its patience, which is after 20 seconds.</summary>
internal sealed class Http3Client : IClient
{
    private static readonly TimeSpan s_age = TimeSpan.FromSeconds(12);

    private readonly IPEndPoint _server;
    private readonly byte[] _request, _piece = new byte[256 * 1024];

    private OpenSslQuic? _connection;
    private long _since;

    public Http3Client(int port)
    {
        _server = new IPEndPoint(IPAddress.Loopback, port);
        byte[] host = "localhost"u8.ToArray(), path = "/huge"u8.ToArray();
        byte[] fields = [0, 0, 0xC0 | 17, 0xC0 | 23, 0x50, (byte)host.Length, .. host, 0x51, (byte)path.Length, .. path]; // GET, https, :authority and :path of the static table (RFC 9204, A)
        _request = [1, (byte)fields.Length, .. fields];
    }

    public void Ask() => AskAsync().GetAwaiter().GetResult();

    private async Task<OpenSslQuic> ConnectAsync()
    {
        if (_connection is not null)
            await _connection.DisposeAsync();
        _since = Stopwatch.GetTimestamp();
        _connection = await OpenSslQuic.ConnectAsync(_server, Environment.GetEnvironmentVariable("SERVER_CERTIFICATE")!, "X25519MLKEM768");
        OpenSslQuic.Stream control = await _connection.OpenAsync(isBidirectional: false);
        await control.WriteAsync((byte[])[0, 4, 0]); // of control, and settings of which none is told
        return _connection;
    }

    private async Task AskAsync()
    {
        OpenSslQuic connection = _connection is not null && Stopwatch.GetElapsedTime(_since) < s_age ? _connection : await ConnectAsync();
        using OpenSslQuic.Stream stream = await connection.OpenAsync();
        await stream.WriteAsync(_request, ends: true);
        int length = 0;
        for (int count; (count = await stream.ReadAsync(_piece)) > 0;)
            length += count;
        if (length < 1024 * 1024)
            throw new InvalidOperationException("A response is not whole.");
    }
}

internal static class Wire
{
    public static byte[] Request(string path, bool isLast) => Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nhost: localhost\r\n{(isLast ? "connection: close\r\n" : "")}\r\n");

    public static Stream Connect(int port, bool isSecure, bool resumes)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
        var network = new NetworkStream(socket, ownsSocket: true);
        if (!isSecure)
            return network;
        var secure = new SslStream(network);
        secure.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13,
            AllowTlsResume = resumes,
            RemoteCertificateValidationCallback = static (_, _, _, _) => true, // it signs itself, and what the client thinks of it is not measured
        });
        return secure.NegotiatedCipherSuite == TlsCipherSuite.TLS_AES_256_GCM_SHA384 ? secure : throw new InvalidOperationException("Another suite was agreed on.");
    }
}
