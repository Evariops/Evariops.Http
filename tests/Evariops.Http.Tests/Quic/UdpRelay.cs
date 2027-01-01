using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Evariops.Http.Tests.Quic;

/// <summary>Stands between one client and the server, and does to their datagrams what a network does.</summary>
internal sealed class UdpRelay : IDisposable
{
    private readonly Socket _forClient = New(), _forServer = New();
    private readonly IPEndPoint _server;
    private readonly Random _random = new(1);
    private Socket? _moved;
    private EndPoint? _client;
    private volatile bool _isOver;

    public UdpRelay(IPEndPoint server)
    {
        _server = server;
        _ = GoAsync(_forClient, fromClient: true);
        _ = GoAsync(_forServer, fromClient: false);
    }

    public IPEndPoint Address => (IPEndPoint)_forClient.LocalEndPoint!;

    /// <summary>The part of the datagrams that is lost, both ways.</summary>
    public double Lost { get; set; }

    public int Carried;

    private volatile bool _losesAnswers;

    /// <summary>The client gets nothing more of the server before it is elsewhere.</summary>
    public void LoseAnswers() => _losesAnswers = true;

    /// <summary>Where the server's datagrams have come from.</summary>
    public ConcurrentDictionary<EndPoint, int> Heard { get; } = new();

    /// <summary>Where the client is as soon as the server has answered it, which it does not hear.</summary>
    public IPAddress? MovesOnceAnswered { get; set; }

    /// <summary>From now on, the client seems to be elsewhere, and is no more where it was.</summary>
    public void Move(IPAddress address)
    {
        Socket before = _moved ?? _forServer;
        _moved = New(address);
        _losesAnswers = false;
        before.Dispose();
        _ = GoAsync(_moved, fromClient: false);
    }

    private static Socket New(IPAddress? address = null)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 * 1024 * 1024, SendBufferSize = 4 * 1024 * 1024 };
        socket.Bind(new IPEndPoint(address ?? IPAddress.Loopback, 0));
        return socket;
    }

    private async Task GoAsync(Socket socket, bool fromClient)
    {
        var datagram = new byte[2048];
        while (true)
        {
            try
            {
                SocketReceiveFromResult came = await socket.ReceiveFromAsync(datagram, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
                if (fromClient)
                    _client = came.RemoteEndPoint;
                else
                    Heard.AddOrUpdate(came.RemoteEndPoint, 1, static (_, n) => n + 1);
                if (!fromClient && MovesOnceAnswered is { } address)
                {
                    MovesOnceAnswered = null;
                    Move(address);
                    return;
                }

                Interlocked.Increment(ref Carried);
                bool isLost;
                lock (_random)
                    isLost = _random.NextDouble() < Lost;
                if (!isLost && (fromClient || !_losesAnswers))
                    await (fromClient ? _moved ?? _forServer : _forClient).SendToAsync(datagram.AsMemory(0, came.ReceivedBytes), SocketFlags.None, fromClient ? _server : _client!);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (_isOver || (!fromClient && socket != (_moved ?? _forServer)))
                    return; // else the client was elsewhere just then, or Windows says that a datagram is longer than this, which Linux cuts
            }
        }
    }

    public void Dispose()
    {
        _isOver = true;
        _forClient.Dispose();
        _forServer.Dispose();
        _moved?.Dispose();
    }
}
