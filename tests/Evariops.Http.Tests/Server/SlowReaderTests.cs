using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;
using Evariops.IO.Rings.Network;

namespace Evariops.Http.Tests.Server;

/// <summary>A connection over a real socket, whose seconds are those of the test.</summary>
public sealed class SlowReaderTests
{
    /// <summary>The kernel tells what the client has taken: one that goes on reading is not cut, however long it takes, and one that stops is.</summary>
    [Theory]
    [InlineData(HttpTransport.Rings)]
    [InlineData(HttpTransport.Sockets)]
    public async Task What_the_client_takes_is_seen(HttpTransport transport)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux alone tells it.");
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        const int Length = 3_000_000;
        CancellationToken cancelled = TestContext.Current.CancellationToken;
        Router router = new Router().MapGet("/", static x => x.Response.Send("application/octet-stream"u8, new byte[Length]));
        var address = new IPEndPoint(IPAddress.Loopback, 0);
        ServerListener listener = Here.HasRings && transport == HttpTransport.Rings
            ? new RingListener(new RingTransport(new RingTransportOptions { MaxUnsentSize = SocketListener.MostUnsent }).Listen(address), handlersMayBlock: false, CancellationToken.None)
            : new SocketListener(address, 10, CancellationToken.None, static e => throw e);
        foreach (bool stops in (bool[])[false, true])
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 16 * 1024 };
            await client.ConnectAsync(listener.Address, cancelled);
            ServerConnection connection = (await listener.AcceptAsync())!;
            Task served = connection.ServeAsync(router, null, isHttp2: false);
            await client.SendAsync("GET / HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n"u8.ToArray(), cancelled);
            var buffer = new byte[64 * 1024];
            long got = 0;
            while (got < (stops ? Length / 4 : Length))
            {
                got += await client.ReceiveAsync(buffer, cancelled);
                await Task.Delay(1, cancelled); // for the kernel to have sent more
                for (int i = 0; i < 15; i++)
                    connection.Tick();
            }

            if (stops)
            {
                await Task.Delay(50, cancelled);
                for (int i = 0; i < 65; i++)
                    connection.Tick();
                await Assert.ThrowsAsync<SocketException>(async () =>
                {
                    while (await client.ReceiveAsync(buffer, cancelled) > 0)
                    {
                    }
                });
            }

            client.Shutdown(SocketShutdown.Send);
            await served.WaitAsync(TimeSpan.FromSeconds(10), cancelled);
            await connection.EndAsync().WaitAsync(TimeSpan.FromSeconds(10), cancelled);
        }

        await listener.UnbindAsync();
        await listener.DisposeAsync();
    }
}
