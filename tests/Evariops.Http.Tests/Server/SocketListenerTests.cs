using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Server;

/// <summary>What a listener does for a client that is gone to be found, and for the process to outlive those that stay.</summary>
public sealed class SocketListenerTests
{
    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static readonly byte[] s_request = "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray();

    private static async Task<Socket> ConnectAsync(IPEndPoint address)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(address, Cancelled);
        return client;
    }

    // ---- A client that is gone --------------------------------------------------------------------------------------

    /// <summary>The kernel tells for when it has a timer, and what for: it is to ask the client's machine, a minute after it was heard.</summary>
    [Theory]
    [InlineData(HttpTransport.Rings)]
    [InlineData(HttpTransport.Sockets)]
    public async Task A_client_that_says_nothing_is_asked_whether_it_is_there(HttpTransport transport)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone tells it.");
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        await using HttpServer server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").UseLogger(null).Configure(o => o.Transport = transport).Build().MapGet("/", static x => x.Response.Text("here"u8));
        server.Start();
        using Socket client = await ConnectAsync(server.Addresses[0]);
        await client.SendAsync(s_request, Cancelled);
        Assert.NotEqual(0, await client.ReceiveAsync(new byte[1000], Cancelled));
        const int ToAsk = 2;
        (int What, double Seconds) timer = default;
        for (int i = 0; i < 1000 && timer.What != ToAsk; i++)
        {
            await Task.Delay(5, Cancelled); // the client is still to say that it has the response
            timer = TimerOf(server.Addresses[0].Port, ((IPEndPoint)client.LocalEndPoint!).Port);
        }

        Assert.Equal(ToAsk, timer.What);
        Assert.InRange(timer.Seconds, 45, 61);
    }

    /// <summary>Of the connection from one port of this machine to another, as <c>/proc/net/tcp</c> tells it.</summary>
    private static (int What, double Seconds) TimerOf(int port, int ofClient)
    {
        string here = $"0100007F:{port:X4}", there = $"0100007F:{ofClient:X4}";
        foreach (string line in File.ReadLines("/proc/net/tcp"))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields[1] != here || fields[2] != there)
                continue;
            string[] timer = fields[5].Split(':');
            return (int.Parse(timer[0], CultureInfo.InvariantCulture), int.Parse(timer[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 100.0);
        }

        return default;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_socket")]
    private static extern ref Socket SocketOf(SocketConnection connection);

    /// <summary>The same on any system, by what its kernel was told.</summary>
    [Fact]
    public async Task Every_connection_is_told_to_ask()
    {
        await using var listener = new SocketListener(new IPEndPoint(IPAddress.Loopback, 0), 10, CancellationToken.None, static e => throw e);
        using (Socket client = await ConnectAsync(listener.Address))
        {
            var connection = (SocketConnection)(await listener.AcceptAsync())!;
            Task served = connection.ServeAsync(new Router().MapGet("/", static x => x.Response.Text("here"u8)), null, isHttp2: false);
            Socket socket = SocketOf(connection);
            Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
            Assert.Equal((60, 20, 3), (Of(SocketOptionName.TcpKeepAliveTime), Of(SocketOptionName.TcpKeepAliveInterval), Of(SocketOptionName.TcpKeepAliveRetryCount)));
            client.Shutdown(SocketShutdown.Both);
            await served.WaitAsync(TimeSpan.FromSeconds(20), Cancelled);
            await connection.EndAsync().WaitAsync(TimeSpan.FromSeconds(20), Cancelled);

            int Of(SocketOptionName name) => (int)socket.GetSocketOption(SocketOptionLevel.Tcp, name)!;
        }
    }

    // ---- Those that stay --------------------------------------------------------------------------------------------

    /// <summary>When the process has hardly any file left to open, who comes waits in the kernel, and is served once there are some again. The server is told of it.</summary>
    [Fact]
    public async Task The_last_files_are_not_for_connections()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone counts them so.");
        var told = new ConcurrentQueue<Exception>();
        var files = new Descriptors { Pretended = 33 }; // and there are more than one already
        await using var listener = new SocketListener(new IPEndPoint(IPAddress.Loopback, 0), 10, CancellationToken.None, told.Enqueue, files);
        using Socket client = await ConnectAsync(listener.Address);
        Task<ServerConnection?> accepting = listener.AcceptAsync().AsTask();
        await Task.Delay(350, Cancelled); // it is looked at three times more
        Assert.False(accepting.IsCompleted);
        Assert.NotEmpty(told);
        Assert.Contains("33 files", Assert.IsType<IOException>(Assert.Single(told.DistinctBy(static e => e.Message))).Message, StringComparison.Ordinal);

        files.Pretended = 0;
        ServerConnection connection = (await accepting.WaitAsync(TimeSpan.FromSeconds(20), Cancelled))!;
        connection.Abort("");
    }

    /// <summary>A server that stops does not wait for that.</summary>
    [Fact]
    public async Task A_listener_that_waits_for_files_ends_as_any()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone counts them so.");
        var listener = new SocketListener(new IPEndPoint(IPAddress.Loopback, 0), 10, CancellationToken.None, static _ => { }, new Descriptors { Pretended = 33 });
        Task<ServerConnection?> accepting = listener.AcceptAsync().AsTask();
        Assert.False(accepting.IsCompleted);
        await listener.UnbindAsync();
        Assert.Null(await accepting.WaitAsync(TimeSpan.FromSeconds(20), Cancelled));
    }
}
