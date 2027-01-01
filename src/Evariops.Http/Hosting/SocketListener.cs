using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Evariops.Http.Hosting;

/// <summary>An address listened to by a socket of .NET.</summary>
internal sealed class SocketListener : ServerListener
{
    /// <summary>
    /// What the kernel holds of a connection and has not sent, when more is written. It would take some megabytes of each client that does not read, which nothing here sees, and which count all the same
    /// in the memory that a container is given. What is on its way is not of that: a fast client far away is sent as much at a time as before. Windows is told no such thing: it is given no more than that at once
    /// (<see cref="SocketWriter"/>).
    /// </summary>
    public const int MostUnsent = 128 * 1024;

    /// <summary>What came of a connection and was not looked at yet, past which no more is received: the kernel has as much for it, then its client waits.</summary>
    public const int MostUnread = 64 * 1024;

    private static readonly TimeSpan s_afterRefusal = TimeSpan.FromMilliseconds(100);

    private readonly Socket _socket;
    private readonly CancellationToken _stopping;
    private readonly Action<Exception> _failed;
    private volatile bool _isUnbound;

    /// <exception cref="SocketException">The address cannot be listened to.</exception>
    public SocketListener(IPEndPoint address, int backlog, CancellationToken stopping, Action<Exception> failed)
    {
        const int Tcp = 6, NotSentLowWater = 25;
        _stopping = stopping;
        _failed = failed;
        _socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (address.Address.Equals(IPAddress.IPv6Any))
                _socket.DualMode = true;
            if (OperatingSystem.IsLinux())
                _socket.SetRawSocketOption(Tcp, NotSentLowWater, BitConverter.GetBytes(MostUnsent)); // the connections that it accepts are born with it
            _socket.Bind(address);
            _socket.Listen(backlog);
            Address = (IPEndPoint)_socket.LocalEndPoint!;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public override IPEndPoint Address { get; }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ServerConnection?> AcceptAsync()
    {
        while (true)
        {
            // Windows accepts into a socket that there is already. .NET makes it, and leaves it to the collector when the listener is closed just then: its client, whom the system has let in, would wait for that long
            Socket? own = OperatingSystem.IsWindows() ? new Socket(_socket.AddressFamily, SocketType.Stream, ProtocolType.Tcp) : null;
            try
            {
                Socket accepted = await _socket.AcceptAsync(own).ConfigureAwait(false);
                own = null;
                return SocketConnection.Of(accepted, _stopping);
            }
            catch (Exception e) when (_isUnbound && e is (ObjectDisposedException or SocketException)) // whatever the kernel calls that: it depends on how far it was
            {
                return null;
            }
            catch (SocketException e)
            {
                // Its client left before it was accepted; or the process has no descriptor left, which time alone gives back
                if (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                    continue;
                _failed(e);
                await Task.Delay(s_afterRefusal).ConfigureAwait(false);
            }
            finally
            {
                own?.Dispose();
            }
        }
    }

    public override ValueTask UnbindAsync()
    {
        _isUnbound = true;
        _socket.Dispose();
        return default;
    }

    public override ValueTask DisposeAsync() => UnbindAsync();
}
