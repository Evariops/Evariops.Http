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

    /// <summary>
    /// How long a client may say nothing before its machine is asked whether it is there, three times: one that lost its power or its network never says so, and a handler that waits for it would do so for good. It is taken for
    /// one that has left, two minutes after it was heard. One that is there and has nothing to say is not concerned.
    /// </summary>
    public static readonly TimeSpan AskedAfter = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan s_afterRefusal = TimeSpan.FromMilliseconds(100);

    private readonly Socket _socket;
    private readonly CancellationToken _stopping;
    private readonly Action<Exception> _failed;
    private readonly Descriptors _descriptors;
    private volatile bool _isUnbound;

    /// <exception cref="SocketException">The address cannot be listened to.</exception>
    public SocketListener(IPEndPoint address, int backlog, CancellationToken stopping, Action<Exception> failed, Descriptors? descriptors = null)
    {
        const int Tcp = 6, NotSentLowWater = 25;
        _descriptors = descriptors ?? new Descriptors();
        _stopping = stopping;
        _failed = failed;
        _socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (address.Address.Equals(IPAddress.IPv6Any))
                _socket.DualMode = true;
            if (OperatingSystem.IsLinux())
            {
                _socket.SetRawSocketOption(Tcp, NotSentLowWater, BitConverter.GetBytes(MostUnsent)); // the connections that it accepts are born with it
                AskWhetherItIsThere(_socket); // and with this
            }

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

    /// <summary>Has the kernel find a client that is gone (<see cref="AskedAfter"/>).</summary>
    public static void AskWhetherItIsThere(Socket socket)
    {
        const int Times = 3, Tcp = 6, MostBetween = 44; // TCP_RTO_MAX_MS
        int seconds = (int)AskedAfter.TotalSeconds;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, seconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, seconds / Times);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, Times);
        if (!OperatingSystem.IsLinux())
            return;
        try
        {
            // What is on its way keeps Linux from asking: that is sent again and again, fifteen times, and for a quarter of an hour. With ten seconds between two at the most, it gives up after about as long
            socket.SetRawSocketOption(Tcp, MostBetween, BitConverter.GetBytes(10_000));
        }
        catch (SocketException)
        {
            // Linux has it since 6.15
        }
    }

    /// <summary>Whether the connections that come are to wait, for the process has hardly any file left to open. That is said each time: the log does not repeat it (<see cref="Journal.FailedAgain"/>).</summary>
    private bool HasToWait()
    {
        if (!_descriptors.AreFew())
            return false;
        _failed(new IOException($"New connections to {Address} wait until others have left: the process may have {_descriptors.Most} files open (ulimit -n), and the last of them are not for connections."));
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ServerConnection?> AcceptAsync()
    {
        while (true)
        {
            if (HasToWait())
            {
                await Task.Delay(s_afterRefusal).ConfigureAwait(false);
                if (_isUnbound)
                    return null;
                continue;
            }

            // Windows accepts into a socket that there is already. .NET makes it, and leaves it to the collector when the listener is closed just then: its client, whom the system has let in, would wait for that long
            Socket? own = OperatingSystem.IsWindows() ? new Socket(_socket.AddressFamily, SocketType.Stream, ProtocolType.Tcp) : null;
            try
            {
                Socket accepted = await _socket.AcceptAsync(own).ConfigureAwait(false);
                own = null;
                _descriptors.Take(accepted);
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
