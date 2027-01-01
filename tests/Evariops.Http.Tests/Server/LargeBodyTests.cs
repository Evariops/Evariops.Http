using System.Buffers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Evariops.Http.Buffers;

namespace Evariops.Http.Tests.Server;

public sealed class LargeBodyOnRingsTests() : LargeBodyTests(HttpTransport.Rings);

public sealed class LargeBodyOnSocketsTests() : LargeBodyTests(HttpTransport.Sockets);

/// <summary>
/// Bodies that are too large to be copied where that can be spared: a ring sends them from where they are, and has the kernel write them where they go. Whatever carries them, and whatever becomes of the connection, a client
/// gets the bytes that it is to get, and memory that is lent serves nobody else.
/// </summary>
public abstract class LargeBodyTests
{
    private const int MiB = 1 << 20;

    private readonly HttpTransport _transport;
    private readonly Logbook _logbook = new();

    protected LargeBodyTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _transport = transport;
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private static readonly byte[] s_bytes = Made(3 * MiB + 17);

    private static byte[] Made(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private HttpServer Started(Router router, bool mayBlock = false, long? most = 30_000_000)
    {
        HttpServer server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").UseRouter(router).UseLogger(_logbook)
            .Configure(options => (options.Transport, options.HandlersMayBlock, options.Limits.MaxRequestBodySize) = (_transport, mayBlock, most)).Build();
        server.Start();
        return server;
    }

    private static async Task<Socket> ConnectAsync(HttpServer server, int? room = null)
    {
        var client = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        if (room is { } bytes)
            client.ReceiveBufferSize = bytes;
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        return client;
    }

    private static Task SendAsync(Socket client, string text) => SendAsync(client, Encoding.Latin1.GetBytes(text));

    private static async Task SendAsync(Socket client, ReadOnlyMemory<byte> bytes)
    {
        using var late = Late();
        while (!bytes.IsEmpty)
            bytes = bytes[await client.SendAsync(bytes, late.Token)..];
    }

    private static CancellationTokenSource Late()
    {
        var late = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        late.CancelAfter(TimeSpan.FromSeconds(20));
        return late;
    }

    private static async Task<byte[]> ReadToEndAsync(Socket client)
    {
        using var late = Late();
        var all = new ArrayBufferWriter<byte>();
        while (await client.ReceiveAsync(all.GetMemory(64 * 1024), late.Token) is > 0 and var length)
            all.Advance(length);
        return all.WrittenSpan.ToArray();
    }

    private static byte[] Asks(string method, string path, string fields = "") => Encoding.Latin1.GetBytes($"{method} {path} HTTP/1.1\r\nHost: a\r\n{fields}\r\n");

    /// <summary>The responses that are there, one behind the other: the first line of each, and its body.</summary>
    private static List<(string Status, byte[] Body)> Split(byte[] all, params ReadOnlySpan<int> withoutBody)
    {
        List<(string, byte[])> responses = [];
        for (ReadOnlySpan<byte> rest = all; !rest.IsEmpty;)
        {
            int end = rest.IndexOf("\r\n\r\n"u8);
            Assert.True(end > 0, $"There is something else behind {responses.Count} responses.");
            string head = Encoding.Latin1.GetString(rest[..end]);
            string? told = head.Split("\r\n").FirstOrDefault(static f => f.StartsWith("Content-Length: ", StringComparison.Ordinal));
            int length = told is null || withoutBody.Contains(responses.Count) ? 0 : int.Parse(told["Content-Length: ".Length..], System.Globalization.CultureInfo.InvariantCulture);
            responses.Add((head[..head.IndexOf('\r')], rest.Slice(end + 4, length).ToArray()));
            rest = rest[(end + 4 + length)..];
        }

        return responses;
    }

    private async Task UntilOverAsync(HttpServer server)
    {
        using var late = Late();
        while (server.ConnectionCount > 0)
            await Task.Delay(5, late.Token);
    }

    // ---- Sent -----------------------------------------------------------------------------------------------

    /// <summary>What is sent from where it is goes between the responses around it, whoever serves them, and a HEAD gets nothing of it.</summary>
    [Theory]
    [InlineData(16 * 1024 - 1, false)]
    [InlineData(16 * 1024, false)]
    [InlineData(MiB, false)]
    [InlineData(3 * MiB, true)]
    public async Task What_nobody_changes_comes_whole_among_other_responses(int length, bool mayBlock)
    {
        byte[] large = Made(length);
        await using HttpServer server = Started(new Router()
            .MapGet("/small", static x => x.Response.Text("small"u8))
            .MapGet("/large", x => x.Response.SendStatic("application/octet-stream"u8, large))
            .MapGet("/later", async x =>
            {
                await Task.Yield();
                x.Response.SendStatic("application/octet-stream"u8, large);
            }), mayBlock);
        using Socket client = await ConnectAsync(server);
        await SendAsync(client, (byte[])[.. Asks("GET", "/small"), .. Asks("GET", "/large"), .. Asks("GET", "/small"), .. Asks("GET", "/later"), .. Asks("HEAD", "/large"), .. Asks("GET", "/large"), .. Asks("GET", "/small", "Connection: close\r\n")]);
        List<(string Status, byte[] Body)> got = Split(await ReadToEndAsync(client), 4);
        Assert.Equal([5, length, 5, length, 0, length, 5], got.Select(static r => r.Body.Length));
        Assert.All(got.Where(r => r.Body.Length == length), r => Assert.True(r.Body.AsSpan().SequenceEqual(large)));
        Assert.Empty(_logbook.Failures);
    }

    /// <summary>What the server has made itself lies in memory of the pool, which is another response's as soon as it has left, and not before: clients that take their time get their own.</summary>
    [Fact]
    public async Task What_is_made_for_one_client_is_not_that_of_another()
    {
        const int Length = 900_000;
        await using HttpServer server = Started(new Router().MapGet("/{letter}", static x => x.Response.Text(new string((char)x.Request.Path[1], Length))));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            char letter = (char)('a' + i);
            using Socket client = await ConnectAsync(server, room: 16 * 1024); // the rest waits in the server
            await SendAsync(client, (byte[])[.. Asks("GET", $"/{letter}"), .. Asks("GET", $"/{letter}"), .. Asks("GET", $"/{letter}", "Connection: close\r\n")]);
            await Task.Delay(100, Cancelled); // the others are answered meanwhile
            List<(string Status, byte[] Body)> got = Split(await ReadToEndAsync(client));
            Assert.Equal(3, got.Count);
            Assert.All(got, r => Assert.True(r.Body.Length == Length && !r.Body.AsSpan().ContainsAnyExcept((byte)letter)));
        }));
        Assert.Empty(_logbook.Failures);
    }

    /// <summary>A handler that fails once it has answered costs its client nothing of the response.</summary>
    [Fact]
    public async Task A_handler_that_fails_once_it_has_answered_has_answered()
    {
        await using HttpServer server = Started(new Router().MapGet("/", static x =>
        {
            x.Response.SendStatic("application/octet-stream"u8, s_bytes);
            throw new NotSupportedException("on purpose");
        }));
        using Socket client = await ConnectAsync(server);
        await SendAsync(client, Asks("GET", "/"));
        Assert.True(Split(await ReadToEndAsync(client)).Single().Body.AsSpan().SequenceEqual(s_bytes));
        Assert.IsType<NotSupportedException>(Assert.Single(_logbook.Failures).Exception);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_leaves_in_the_middle_of_it_is_no_failure(bool isReset)
    {
        await using HttpServer server = Started(new Router().MapGet("/", static x => x.Response.SendStatic("application/octet-stream"u8, s_bytes)));
        for (int i = 0; i < 10; i++)
        {
            using Socket client = await ConnectAsync(server);
            await SendAsync(client, Asks("GET", "/"));
            using var late = Late();
            Assert.True(await client.ReceiveAsync(new byte[1000 * (i + 1)], late.Token) > 0);
            if (isReset)
                client.LingerState = new LingerOption(true, 0);
        }

        await UntilOverAsync(server);
        Assert.Empty(_logbook.Failures);
    }

    // ---- Received -------------------------------------------------------------------------------------------

    private static readonly Router s_hashes = new Router().MapPost("/hash", static async x =>
    {
        await x.Request.ReadWholeAsync(4 * MiB);
        x.Response.Text(Convert.ToHexString(SHA256.HashData(x.Request.Body)));
    });

    /// <summary>However it comes, and with the next request right behind it.</summary>
    [Theory]
    [InlineData(4 * 1024, 1000)]
    [InlineData(20_000, 1000)]
    [InlineData(64 * 1024, 7000)]
    [InlineData(128 * 1024 + 1, 100_000)]
    [InlineData(MiB, 1)]
    [InlineData(MiB, 50_000)]
    [InlineData(3 * MiB + 17, 3 * MiB)]
    public async Task A_large_body_comes_whole_and_nothing_of_what_is_behind_it(int length, int first)
    {
        await using HttpServer server = Started(s_hashes);
        using Socket client = await ConnectAsync(server);
        ReadOnlyMemory<byte> all = (byte[])[.. Asks("POST", "/hash", $"Content-Length: {length}\r\n"), .. s_bytes.AsSpan(0, length), .. Asks("POST", "/hash", "Content-Length: 3\r\n"), .. "abc"u8, .. Asks("POST", "/hash", "Connection: close\r\n")];
        int head = all.Length - length;
        await SendAsync(client, all[..(60 + first)]);
        await Task.Delay(50, Cancelled); // the server waits for the rest
        await SendAsync(client, all[(60 + first)..]);
        Assert.True(head > 60);
        string[] got = [.. Split(await ReadToEndAsync(client)).Select(static r => Encoding.Latin1.GetString(r.Body))];
        Assert.Equal([Convert.ToHexString(SHA256.HashData(s_bytes.AsSpan(0, length))), Convert.ToHexString(SHA256.HashData("abc"u8)), Convert.ToHexString(SHA256.HashData([]))], got);
        Assert.Empty(_logbook.Failures);
    }

    /// <summary>Many at once, of any size and by any pieces: the memory of one is that of another right after.</summary>
    [Fact]
    public async Task No_body_has_anything_of_another()
    {
        await using HttpServer server = Started(s_hashes);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async seed =>
        {
            var random = new Random(seed);
            byte[] own = Made(MiB + seed);
            using Socket client = await ConnectAsync(server);
            for (int i = 0; i < 25; i++)
            {
                ReadOnlyMemory<byte> body = own.AsMemory(random.Next(1000), random.Next(MiB - 1000));
                await SendAsync(client, Asks("POST", "/hash", $"Content-Length: {body.Length}\r\n"));
                for (ReadOnlyMemory<byte> rest = body; !rest.IsEmpty;)
                {
                    int piece = Math.Min(rest.Length, random.Next(1, 400_000));
                    await SendAsync(client, rest[..piece]);
                    rest = rest[piece..];
                }

                using var late = Late();
                var answer = new byte[4096];
                int length = await client.ReceiveAsync(answer, late.Token);
                Assert.EndsWith(Convert.ToHexString(SHA256.HashData(body.Span)), Encoding.Latin1.GetString(answer, 0, length));
            }
        }));
        Assert.Empty(_logbook.Failures);
    }

    [Fact]
    public async Task A_client_that_waits_to_be_told_sends_a_large_body_then()
    {
        await using HttpServer server = Started(s_hashes);
        using Socket client = await ConnectAsync(server);
        await SendAsync(client, Asks("POST", "/hash", $"Content-Length: {MiB}\r\nExpect: 100-continue\r\nConnection: close\r\n"));
        using var late = Late();
        var told = new byte[100];
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", Encoding.Latin1.GetString(told, 0, await client.ReceiveAsync(told, late.Token)));
        await SendAsync(client, s_bytes.AsMemory(0, MiB));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(s_bytes.AsSpan(0, MiB))), Encoding.Latin1.GetString(Split(await ReadToEndAsync(client)).Single().Body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_leaves_before_the_end_of_its_body_is_told_of_to_its_handler(bool isReset)
    {
        var heard = new TaskCompletionSource<Exception?>();
        await using HttpServer server = Started(new Router().MapPost("/", async x => heard.SetResult(await Record.ExceptionAsync(async () => await x.Request.ReadWholeAsync(MiB)))));
        using (Socket client = await ConnectAsync(server))
        {
            await SendAsync(client, Asks("POST", "/", $"Content-Length: {MiB}\r\n"));
            await SendAsync(client, s_bytes.AsMemory(0, 300_000));
            await Task.Delay(50, Cancelled);
            if (isReset)
                client.LingerState = new LingerOption(true, 0);
        }

        Assert.IsAssignableFrom<IOException>(await heard.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancelled));
        await UntilOverAsync(server);
        Assert.Empty(_logbook.Failures);
    }

    // ---- What a handler waits for no more -------------------------------------------------------------------

    /// <summary>
    /// A handler that waits no longer for a body answers. Whoever waits all the same is told at once that it is over, what still comes is dropped, and the connection serves the next request: what HAProxy does of a response
    /// that comes before the end of its request.
    /// </summary>
    [Theory]
    [InlineData(40_000, 100)]
    [InlineData(MiB, 300_000)]
    [InlineData(MiB, 0)]
    public async Task A_body_that_nobody_waits_for_any_more_is_dropped(int length, int first)
    {
        Task? waiting = null;
        await using HttpServer server = Started(new Router()
            .MapPost("/gives/up", async x =>
            {
                waiting = x.Request.ReadWholeAsync(MiB).AsTask();
                await Task.WhenAny(waiting, Task.Delay(100, CancellationToken.None));
                x.Response.Text("too long"u8);
            })
            .MapGet("/next", static x => x.Response.Text("next"u8)));
        using Socket client = await ConnectAsync(server);
        await SendAsync(client, Asks("POST", "/gives/up", $"Content-Length: {length}\r\n"));
        await SendAsync(client, s_bytes.AsMemory(0, first));
        using var late = Late();
        var answer = new byte[1000];
        Assert.EndsWith("\r\n\r\ntoo long", Encoding.Latin1.GetString(answer, 0, await client.ReceiveAsync(answer, late.Token))); // though its client still sends
        await Assert.ThrowsAnyAsync<IOException>(() => waiting!.WaitAsync(TimeSpan.FromSeconds(5), Cancelled));
        await SendAsync(client, (byte[])[.. s_bytes.AsSpan(first, length - first), .. Asks("GET", "/next"), .. Asks("GET", "/next", "Connection: close\r\n")]);
        Assert.Equal(["next", "next"], Split(await ReadToEndAsync(client)).Select(static r => Encoding.Latin1.GetString(r.Body)));
        Assert.Empty(_logbook.Failures);
    }

    /// <summary>Again and again on one connection, at the moment that the last byte comes: whichever is first, what is dropped is that body, all of it and nothing else.</summary>
    [Fact]
    public async Task Whenever_it_is_given_up_the_next_request_is_whole()
    {
        await using HttpServer server = Started(new Router()
            .MapPost("/gives/up/{after}", async x =>
            {
                Task waiting = x.Request.ReadWholeAsync(MiB).AsTask();
                x.Request.TryGetParameter("after"u8, out int spins);
                await Task.Yield();
                Thread.SpinWait(spins);
                x.Response.Text("up"u8);
                _ = waiting.ContinueWith(static t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            })
            .MapPost("/hash", static async x =>
            {
                await x.Request.ReadWholeAsync(MiB);
                x.Response.Text(Convert.ToHexString(SHA256.HashData(x.Request.Body)));
            }));
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async seed =>
        {
            var random = new Random(seed);
            using Socket client = await ConnectAsync(server);
            using var late = Late();
            for (int i = 0; i < 60; i++)
            {
                int given = random.Next(200_000), length = random.Next(1, 200_000);
                await SendAsync(client, (byte[])[.. Asks("POST", $"/gives/up/{random.Next(20_000)}", $"Content-Length: {given}\r\n"), .. s_bytes.AsSpan(0, given / 2)]);
                await SendAsync(client, (byte[])[.. s_bytes.AsSpan(given / 2, given - given / 2), .. Asks("POST", "/hash", $"Content-Length: {length}\r\n"), .. s_bytes.AsSpan(i, length)]);
                string got = "", expected = Convert.ToHexString(SHA256.HashData(s_bytes.AsSpan(i, length)));
                var answer = new byte[4096];
                while (!got.EndsWith(expected, StringComparison.Ordinal))
                {
                    int come = await client.ReceiveAsync(answer, late.Token);
                    Assert.True(come > 0, $"{seed}, {i}: {got}");
                    got += Encoding.Latin1.GetString(answer, 0, come);
                }

                Assert.Contains("\r\n\r\nupHTTP/1.1 200 OK\r\n", got);
            }
        }));
        Assert.Empty(_logbook.Failures);
    }

    /// <summary>The memory of a body that is given up may be written to by the kernel, and is nobody else's as long as that lasts.</summary>
    [Fact]
    public async Task What_comes_of_it_is_written_over_nothing_else()
    {
        await using HttpServer server = Started(new Router().MapPost("/gives/up", static async x =>
        {
            _ = x.Request.ReadWholeAsync(MiB).AsTask().ContinueWith(static t => t.Exception, TaskScheduler.Default);
            await Task.Delay(20, CancellationToken.None);
            x.Response.Text("up"u8);
        }));
        byte[] ones = [.. Enumerable.Repeat((byte)0xff, MiB)];
        using Socket client = await ConnectAsync(server);
        using var late = Late();
        for (int i = 0; i < 10; i++)
        {
            await SendAsync(client, Asks("POST", "/gives/up", $"Content-Length: {MiB}\r\n"));
            await SendAsync(client, ones.AsMemory(0, 200_000));
            Assert.True(await client.ReceiveAsync(new byte[1000], late.Token) > 0);
            byte[][] rented = [.. Enumerable.Range(0, 40).Select(static _ => Arrays.Shared.Rent(MiB))];
            Array.ForEach(rented, static r => r.AsSpan().Clear());
            await SendAsync(client, ones.AsMemory(200_000));
            await Task.Delay(20, Cancelled);
            Assert.All(rented, static r => Assert.False(r.AsSpan().ContainsAnyExcept((byte)0)));
            Array.ForEach(rented, static r => Arrays.Shared.Return(r));
        }
    }

    /// <summary>One that is much larger than any handler would get is not taken for the sake of the connection: the client has its answer, and the connection ends.</summary>
    [Fact]
    public async Task More_than_a_handler_would_get_is_not_dropped_for_ever()
    {
        await using HttpServer server = Started(new Router().MapPost("/", static x => x.Response.Text("no"u8)), most: 100_000);
        using Socket client = await ConnectAsync(server);
        await SendAsync(client, Asks("POST", "/", $"Content-Length: {3 * MiB}\r\n"));
        await SendAsync(client, s_bytes.AsMemory(0, 3 * MiB));
        await SendAsync(client, Asks("POST", "/"));
        client.Shutdown(SocketShutdown.Send);
        Assert.Equal(["no"], Split(await ReadToEndAsync(client)).Select(static r => Encoding.Latin1.GetString(r.Body)));
        Assert.Empty(_logbook.Failures);
    }
}
