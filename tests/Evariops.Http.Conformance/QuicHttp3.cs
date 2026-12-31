using System.Buffers;
using Evariops.Http.Hosting;
using Evariops.Http.Http3;
using Evariops.Http.Quic;
using static Evariops.Http.Conformance.QuicClient;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Conformance;

/// <summary>HTTP/3 as it is served over the QUIC of this repository: from the datagrams of a client up to what a handler does, and back.</summary>
public sealed class QuicHttp3(StrictIdentity strict) : IClassFixture<StrictIdentity>, IDisposable
{
    private sealed class Watch(IQuicConnection connection, CancellationToken stopping) : ConnectionWatch(stopping)
    {
        protected internal override void Abort(string reason) => connection.CloseAsync((long)Http3Error.None);
    }

    private static readonly byte[] s_large = QuicClient.Random(3_000_000);

    private static readonly QuicLimits s_limits = new(ConnectionWindow: 1 << 20, StreamWindow: 512 * 1024, OneWayStreamWindow: 64 * 1024, Http3Connection.MostRequests, Http3Connection.MostOthers, IdleTimeout: 30_000);

    private static readonly Router s_router = new Router()
        .Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, "root"u8);
            return default;
        })
        .Map(Verb.Get, "/large", static exchange =>
        {
            exchange.Response.SendStatic("application/octet-stream"u8, s_large);
            return default;
        })
        .Map(Verb.Post, "/", static async exchange =>
        {
            await exchange.Request.ReadWholeAsync(1_000_000);
            byte[] body = exchange.Request.Body.ToArray();
            exchange.Response.Send("text/plain"u8, body);
        });

    private readonly CancellationTokenSource _stopping = new();
    private QuicClient? _client;

    public void Dispose()
    {
        _client?.Dispose();
        _stopping.Dispose();
    }

    private (QuicClient Client, Task Served) Serve(byte[]? parameters = null)
    {
        _client = new QuicClient(strict.Identity, s_limits, parameters ?? Parameters(data: 100_000_000, streamData: 10_000_000)).Connect();
        Task served = new Http3Connection(_client.Link, s_router, new Watch(_client.Link, _stopping.Token)).RunAsync();
        _client.Say(QuicClient.Stream(2, 0, [0, .. Frame(Settings)]));
        return (_client, served);
    }

    /// <summary>Takes and acknowledges what the server sends, until this is so.</summary>
    private static async Task UntilAsync(QuicClient client, Func<bool> isSo)
    {
        for (int i = 0; !isSo(); i++)
        {
            Assert.True(i < 5000, "It does not come.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
            client.Now += 1000;
            client.Hear();
            client.AcknowledgeAll();
        }
    }

    private static async Task<List<(long Type, byte[] Payload)>> AnswerAsync(QuicClient client, long id)
    {
        await UntilAsync(client, () => client.IsEnded(id));
        return Read(client.Sent(id).Bytes);
    }

    [Fact]
    public async Task A_request_has_its_response()
    {
        (QuicClient client, _) = Serve();
        client.Say(QuicClient.Stream(0, 0, Get(), isLast: true));
        List<(long Type, byte[] Payload)> answer = await AnswerAsync(client, 0);
        Assert.Equal(200, StatusOf(answer[0].Payload));
        Assert.Equal("root"u8.ToArray(), BodyOf(answer));
        Assert.Equal(0, client.Sent(3).Bytes[0]); // the settings of the server, on a stream of its own
        Assert.Equal(Settings, client.Sent(3).Bytes[1]);
    }

    /// <summary>More requests than there may be at a time, one after the other.</summary>
    [Fact]
    public async Task Many_requests_have_theirs()
    {
        (QuicClient client, _) = Serve();
        for (int i = 0; i < 1000; i += 100)
        {
            for (int at = i; at < i + 100; at++)
                client.Send(client.Packet(Application, QuicClient.Stream(4 * at, 0, Get(), isLast: true)));
            await UntilAsync(client, () => client.IsEnded(4 * (i + 99)));
            for (int at = i; at < i + 100; at++)
                Assert.Equal("root"u8.ToArray(), BodyOf(await AnswerAsync(client, 4 * at)));
        }

        Assert.Empty(client.Ends);
    }

    [Fact]
    public async Task A_body_comes_and_goes_back()
    {
        (QuicClient client, _) = Serve();
        byte[] body = QuicClient.Random(400_000), all = [.. Block(Request("POST")), .. Frame(Data, body)];
        for (int at = 0; at < all.Length; at += 1100)
            client.Send(client.Packet(Application, QuicClient.Stream(0, at, all[at..Math.Min(all.Length, at + 1100)], isLast: at + 1100 >= all.Length)));
        Assert.Equal(body, BodyOf(await AnswerAsync(client, 0)));
    }

    /// <summary>The client takes 100 KB at a time, and the server goes on each time that it takes more.</summary>
    [Fact]
    public async Task A_large_response_comes_as_the_client_takes_it()
    {
        (QuicClient client, _) = Serve(Parameters(data: 100_000, streamData: 100_000));
        client.Say(QuicClient.Stream(0, 0, Get("/large"), isLast: true));
        for (long most = 100_000; !client.IsEnded(0); most += 100_000)
        {
            await UntilAsync(client, () => client.IsEnded(0) || client.Taken(0) >= most - 10_000); // the control stream has its part of it
            Assert.InRange(client.Taken(0), 0, most);
            client.Say([.. QuicClient.Frame(FrameType.MaxData, most + 100_000), .. QuicClient.Frame(FrameType.MaxStreamData, 0, most + 100_000)]);
        }

        Assert.Equal(s_large, BodyOf(await AnswerAsync(client, 0)));
    }

    /// <summary>RFC 9114, 8: an error of HTTP/3 ends the connection, under its own number.</summary>
    [Fact]
    public async Task An_error_of_HTTP_ends_the_connection()
    {
        (QuicClient client, Task served) = Serve();
        client.Say(QuicClient.Stream(6, 0, [0, .. Frame(Settings)])); // a second stream of control
        await UntilAsync(client, () => client.Ends.Length > 0);
        Assert.Equal((Application, FrameType.CloseByApplication, (long)Http3Error.StreamCreation), client.Ends[0]);
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>Whoever serves the connection has done with it when the client leaves.</summary>
    [Fact]
    public async Task A_client_leaves()
    {
        (QuicClient client, Task served) = Serve(Parameters(data: 100_000, streamData: 100_000));
        client.Say(QuicClient.Stream(0, 0, Get("/large"), isLast: true));
        await UntilAsync(client, () => client.Taken(0) > 0);
        client.Say(QuicClient.Frame(FrameType.CloseByApplication, (long)Http3Error.None, 0));
        await served.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
