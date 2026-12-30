using System.Net;
using System.Net.Sockets;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests.Server;

/// <summary>A connection over a real socket, whose seconds are those of the test.</summary>
public sealed class SocketConnectionTests
{
    /// <summary>The kernel tells what the client has taken: one that goes on reading is not cut, however long it takes, and one that stops is.</summary>
    [Fact]
    public async Task What_the_client_takes_is_seen()
    {
        const int Length = 3_000_000;
        CancellationToken cancelled = TestContext.Current.CancellationToken;
        Router router = new Router().MapGet("/", static x => x.Respond("application/octet-stream"u8, new byte[Length]));
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        foreach (bool stops in (bool[])[false, true])
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 16 * 1024 };
            await client.ConnectAsync(listener.LocalEndPoint!, cancelled);
            SocketConnection connection = SocketConnection.Of(await listener.AcceptAsync(cancelled), CancellationToken.None);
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
    }
}
