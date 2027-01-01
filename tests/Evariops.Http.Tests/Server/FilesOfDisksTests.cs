using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.Files;
using Evariops.Http.Tests.Tls;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Server;

/// <summary>Files that a disk has to bring, or that leave from the system's cache: they arrive whole, and nobody waits for the disk of another.</summary>
public sealed class FilesOfDisksTests : IDisposable
{
    /// <summary>Who serves the requests.</summary>
    public enum By
    {
        Rings,
        RingsAndThreadPool,
        Sockets,
    }

    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(30);

    // One on a disk, whose file system tells what it has in memory; one in memory, whose file system does not, as that of a container's image
    private readonly string _onDisk = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"files-{Guid.NewGuid():n}")).FullName;
    private readonly string _mute = Directory.CreateDirectory(Path.Combine(OperatingSystem.IsLinux() ? "/dev/shm" : Path.GetTempPath(), $"evariops-disks-{Guid.NewGuid():n}")).FullName;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Directory.Delete(_onDisk, recursive: true);
        Directory.Delete(_mute, recursive: true);
    }

    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static void Make(string path, byte[] content)
    {
        using FileStream file = File.Create(path);
        file.Write(content);
        file.Flush(flushToDisk: true); // only what is on the disk can leave the cache
    }

    [DllImport("libc")]
    private static extern int posix_fadvise(int file, long offset, long length, int advice);

    /// <summary>The next one to read it waits for the disk, on Linux. Elsewhere nobody asks whether it has to.</summary>
    internal static void Forget(string path)
    {
        if (!OperatingSystem.IsLinux())
            return;
        const int DontNeed = 4;
        using var file = File.OpenHandle(path);
        Assert.Equal(0, posix_fadvise((int)file.DangerousGetHandle(), 0, 0, DontNeed));
    }

    private static HttpServer Start(Router router, By by, params TlsCertificate[] tls)
    {
        Assert.SkipUnless(by == By.Sockets || Here.HasRings, "io_uring is not available here.");
        HttpServerBuilder builder = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0").ListenHttp2("http://127.0.0.1:0").UseRouter(router).Configure(o =>
        {
            o.Transport = by == By.Sockets ? HttpTransport.Sockets : HttpTransport.Rings;
            o.HandlersMayBlock = by == By.RingsAndThreadPool;
        });
        HttpServer server = (tls.Length == 0 ? builder : builder.Listen("https://127.0.0.1:0").UseUsual(tls)).Build();
        server.Start();
        return server;
    }

    private static async Task<byte[]> GetAsync(HttpServer server, string path, Version version, string? accepts = null)
    {
        using var client = new HttpClient();
        return await GetAsync(client, server, path, version, accepts);
    }

    private static async Task<byte[]> GetAsync(HttpClient client, HttpServer server, string path, Version version, string? accepts = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Addresses[version.Major == 2 ? 1 : 0].Port}{path}") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        if (accepts is not null)
            request.Headers.Add("Accept-Encoding", accepts);
        using HttpResponseMessage response = await client.SendAsync(request, Cancelled).WaitAsync(s_guard, Cancelled);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(accepts is null ? [] : [accepts], response.Content.Headers.ContentEncoding);
        return await response.Content.ReadAsByteArrayAsync(Cancelled);
    }

    private static void Same(byte[] expected, byte[] actual) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{actual.Length} bytes in the place of {expected.Length}, which differ from {expected.AsSpan().CommonPrefixLength(actual)} on");

    public static MatrixTheoryData<By, int, bool> Files => new([By.Rings, By.RingsAndThreadPool, By.Sockets], [0, 1, 5_000, 65_536, 65_537, 900_000, 3_012_345], [false, true]);

    /// <summary>On each side of what is read at once, of what leaves without a copy, and of what is kept.</summary>
    [Theory]
    [MemberData(nameof(Files))]
    public async Task A_file_arrives_whole_wherever_it_is(By by, int size, bool isMute)
    {
        string directory = isMute ? _mute : _onDisk;
        byte[] content = Bytes(size), compressed = Bytes(size / 2 + 1);
        Make(Path.Combine(directory, "a"), content);
        Make(Path.Combine(directory, "a.br"), compressed);
        await Task.Delay(150, Cancelled); // left alone for long enough to be kept
        var cache = new FileCache();
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(directory, cache)), by);
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            cache.Clear();
            Forget(Path.Combine(directory, "a"));
            Forget(Path.Combine(directory, "a.br"));
            for (int time = 0; time < 3; time++) // from the disk, then from the system's cache or ours
            {
                Same(content, await GetAsync(server, "/files/a", version));
                Same(compressed, await GetAsync(server, "/files/a", version, "br"));
            }
        }

        Assert.Equal(size > 1 << 20 ? (size / 2 + 1 > 1 << 20 ? 0 : 1) : 2, cache.Count);
    }

    /// <summary>Many ask for a file that changes meanwhile, each time after it was left alone for long enough to be kept, or not: whoever asks once it has changed has it as it is since, or later.</summary>
    [Theory]
    [InlineData(By.Rings, 1)]
    [InlineData(By.Rings, 2)]
    [InlineData(By.Sockets, 1)]
    public async Task Nobody_is_given_a_file_as_it_was_before_they_asked(By by, int major)
    {
        string path = Path.Combine(_onDisk, "a"), next = Path.Combine(_onDisk, "next");
        int there = 0;
        File.WriteAllText(path, "0");
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk)), by);
        using var over = new CancellationTokenSource();
        long answers = 0;
        Task[] clients = [.. Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            using var client = new HttpClient(); // which keeps its connection: one for each request would take all the ports that there are
            while (!over.IsCancellationRequested)
            {
                int before = Volatile.Read(ref there);
                int got = int.Parse(Encoding.ASCII.GetString(await GetAsync(client, server, "/files/a", new Version(major, major == 1 ? 1 : 0))), System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(got >= before, $"{got} once {before} was there");
                Interlocked.Increment(ref answers);
            }
        }, Cancelled))];
        for (int i = 1; i <= 9 && !clients.Any(static c => c.IsCompleted); i++)
        {
            File.WriteAllText(next, $"{i}");
            Disk.Move(next, path);
            Volatile.Write(ref there, i);
            await Task.Delay(i % 3 == 0 ? 20 : 160, Cancelled);
        }

        over.Cancel();
        await Task.WhenAll(clients).WaitAsync(s_guard, Cancelled);
        Assert.True(answers > 200, $"{answers}");
    }

    /// <summary>By TLS its bytes have to be seen, wherever they come from.</summary>
    [Theory]
    [InlineData(By.Rings)]
    [InlineData(By.Sockets)]
    public async Task A_file_goes_through_TLS(By by)
    {
        Assert.SkipUnless(UnderTest.Cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of this.");
        byte[] content = Bytes(3_012_345);
        Make(Path.Combine(_onDisk, "a"), content);
        using var identity = new TestIdentity(TlsSignature.EcdsaP384);
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk)), by, identity.ToCertificate());
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            (string scheme, SocketsHttpHandler handler) = OpenSslStream.WebHandler(server.Addresses[2], identity.CertificateFile, version);
            using var client = new HttpClient(handler);
            Forget(Path.Combine(_onDisk, "a"));
            for (int time = 0; time < 2; time++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{scheme}://127.0.0.1:{server.Addresses[2].Port}/files/a") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage response = await client.SendAsync(request, Cancelled).WaitAsync(s_guard, Cancelled);
                Same(content, await response.Content.ReadAsByteArrayAsync(Cancelled));
            }
        }
    }

    public static MatrixTheoryData<By, int, bool> Parts => new([By.Rings, By.RingsAndThreadPool, By.Sockets], [65_537, 900_000, 3_012_345], [false, true]);

    /// <summary>A part begins and ends anywhere, on each side of what is read or sent at once, and what follows it on the connection is in its place.</summary>
    [Theory]
    [MemberData(nameof(Parts))]
    public async Task A_part_of_a_file_arrives_whole(By by, int size, bool isTls)
    {
        Assert.SkipUnless(!isTls || UnderTest.Cryptography.Supports(TlsSignature.EcdsaP384), "The cryptography below has not all of this.");
        byte[] content = Bytes(size);
        string path = Path.Combine(_onDisk, "a");
        Make(path, content);
        await Task.Delay(150, Cancelled);
        using var identity = new TestIdentity(TlsSignature.EcdsaP384);
        var cache = new FileCache();
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk, cache)), by, isTls ? [identity.ToCertificate()] : []);
        foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
        {
            (string scheme, SocketsHttpHandler handler) = isTls ? OpenSslStream.WebHandler(server.Addresses[2], identity.CertificateFile, version) : ("http", new SocketsHttpHandler());
            handler.MaxConnectionsPerServer = 1;
            using var client = new HttpClient(handler);
            string address = $"{scheme}://127.0.0.1:{server.Addresses[isTls ? 2 : version.Major == 2 ? 1 : 0].Port}";
            cache.Clear();
            Forget(path);
            foreach ((int from, int to) in ((int, int)[])[(size / 2, size - 1), (0, 0), (0, size - 1), (1, size - 1), (65_535, 65_536), (size - 1, size - 1), (12_345, 65_536), (0, 65_535)])
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address + "/files/a") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                request.Headers.Range = new(from, to);
                using HttpResponseMessage response = await client.SendAsync(request, Cancelled).WaitAsync(s_guard, Cancelled);
                Assert.Equal((HttpStatusCode.PartialContent, $"bytes {from}-{to}/{size}", to - from + 1L),
                    (response.StatusCode, response.Content.Headers.ContentRange?.ToString(), response.Content.Headers.ContentLength));
                Same(content[from..(to + 1)], await response.Content.ReadAsByteArrayAsync(Cancelled));
            }

            using var past = new HttpRequestMessage(HttpMethod.Get, address + "/files/a") { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            past.Headers.Range = new(size, null);
            using HttpResponseMessage none = await client.SendAsync(past, Cancelled).WaitAsync(s_guard, Cancelled);
            Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, $"bytes */{size}"), (none.StatusCode, none.Content.Headers.ContentRange?.ToString()));
        }
    }

    /// <summary>What a client has already does not come again, over any version, and the files that are opened to know it are closed.</summary>
    [Theory]
    [InlineData(By.Rings)]
    [InlineData(By.Sockets)]
    public async Task What_a_client_has_is_not_sent_again(By by)
    {
        Make(Path.Combine(_onDisk, "kept"), Bytes(5_000));
        Make(Path.Combine(_onDisk, "large"), Bytes(3_012_345));
        await Task.Delay(2_100, Cancelled); // a file has a date once the second in which it was written is over
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk)), by);
        using var client = new HttpClient();
        foreach (string name in (string[])["kept", "large"])
        {
            foreach (Version version in (Version[])[HttpVersion.Version11, HttpVersion.Version20])
            {
                string address = $"http://127.0.0.1:{server.Addresses[version.Major == 2 ? 1 : 0].Port}/files/{name}";
                using var first = new HttpRequestMessage(HttpMethod.Head, address) { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                using HttpResponseMessage head = await client.SendAsync(first, Cancelled).WaitAsync(s_guard, Cancelled);
                Assert.NotNull(head.Headers.ETag);
                Assert.NotNull(head.Content.Headers.LastModified);
                for (int time = 0; time < 20; time++)
                {
                    using var again = new HttpRequestMessage(HttpMethod.Get, address) { Version = version, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
                    if (time % 2 == 0)
                        again.Headers.IfNoneMatch.Add(head.Headers.ETag);
                    else
                        again.Headers.IfModifiedSince = head.Content.Headers.LastModified;
                    using HttpResponseMessage response = await client.SendAsync(again, Cancelled).WaitAsync(s_guard, Cancelled);
                    Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
                    Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancelled));
                }
            }
        }

        string large = Path.Combine(_onDisk, "large");
        if (OperatingSystem.IsLinux())
            Assert.DoesNotContain(large, Directory.GetFiles("/proc/self/fd").Select(static fd => new FileInfo(fd).LinkTarget));
        else
            File.OpenHandle(large, share: FileShare.None).Dispose(); // which Windows does not do for a file that is open
    }

    /// <summary>Only where nothing is between the file and the client, and where its thread may not wait.</summary>
    [Theory]
    [InlineData(By.Rings, true)]
    [InlineData(By.RingsAndThreadPool, false)]
    [InlineData(By.Sockets, false)]
    public async Task Files_leave_as_they_are_over_HTTP1_in_clear_on_a_ring(By by, bool isSo)
    {
        Router router = new Router().Map(Verb.Get, "/", static exchange =>
        {
            exchange.Response.Send("text/plain"u8, exchange.Core.TakesFiles ? "files"u8 : "bytes"u8);
            return default;
        });
        await using HttpServer server = Start(router, by);
        Assert.Equal(isSo ? "files" : "bytes", Encoding.ASCII.GetString(await GetAsync(server, "/", HttpVersion.Version11)));
        Assert.Equal("bytes", Encoding.ASCII.GetString(await GetAsync(server, "/", HttpVersion.Version20)));
    }

    /// <summary>What a client asks for at once comes in order, files, heads alone and others.</summary>
    [Theory]
    [InlineData(By.Rings)]
    [InlineData(By.Sockets)]
    public async Task Requests_sent_together_are_answered_in_order(By by)
    {
        byte[] large = Bytes(2_000_000), small = Bytes(1000);
        Make(Path.Combine(_onDisk, "large"), large);
        Make(Path.Combine(_onDisk, "small"), small);
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk)), by);
        Forget(Path.Combine(_onDisk, "large"));
        using var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await client.SendAsync(Encoding.ASCII.GetBytes(string.Concat(((string[])["GET /files/large", "GET /files/small", "HEAD /files/large", "GET /files/large", "GET /files/small"]).Select(static line => $"{line} HTTP/1.1\r\nHost: a\r\n\r\n"))), Cancelled);
        await using var stream = new BufferedStream(new NetworkStream(client));
        foreach ((byte[] expected, bool hasBody) in ((byte[], bool)[])[(large, true), (small, true), (large, false), (large, true), (small, true)])
        {
            var head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                head.Append((char)stream.ReadByte());
            Assert.StartsWith("HTTP/1.1 200", head.ToString(), StringComparison.Ordinal);
            Assert.Contains($"Content-Length: {expected.Length}\r\n", head.ToString(), StringComparison.Ordinal);
            if (!hasBody)
                continue;
            var body = new byte[expected.Length];
            await stream.ReadExactlyAsync(body, Cancelled).AsTask().WaitAsync(s_guard, Cancelled);
            Same(expected, body);
        }
    }

    /// <summary>Those who want a file that nobody has read yet get it, and it does not come into memory once for each.</summary>
    [Theory]
    [InlineData(By.Rings)]
    [InlineData(By.Sockets)]
    public async Task Many_ask_for_the_same_file_at_once(By by)
    {
        byte[] content = Bytes(900_000);
        Make(Path.Combine(_onDisk, "a"), content);
        await Task.Delay(150, Cancelled);
        var cache = new FileCache();
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk, cache)), by);
        Forget(Path.Combine(_onDisk, "a"));
        await Task.WhenAll(Enumerable.Range(0, 60).Select(async n => Same(content, await GetAsync(server, "/files/a", n % 2 == 0 ? HttpVersion.Version11 : HttpVersion.Version20))));
        Assert.Equal((1, 1, 59), (cache.Count, cache.Misses, cache.Hits));
    }

    /// <summary>One that is cut while it is sent: its client sees that it has not all of it, and the others are served.</summary>
    [Theory]
    [InlineData(By.Rings)]
    [InlineData(By.Sockets)]
    public async Task A_file_that_becomes_shorter_ends_its_connection(By by)
    {
        const int Size = 64 << 20; // more than the sockets hold
        string path = Path.Combine(_onDisk, "a");
        Make(path, Bytes(Size));
        Make(Path.Combine(_onDisk, "small"), Bytes(10));
        await using HttpServer server = Start(new Router().Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(_onDisk)), by);
        using var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(server.Addresses[0], Cancelled);
        await client.SendAsync("GET /files/a HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray(), Cancelled);
        var buffer = new byte[1 << 20];
        long got = await client.ReceiveAsync(buffer, Cancelled);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) // the server has it open: who wants it alone waits, on Windows
            file.SetLength(1000);
        try
        {
            while (await client.ReceiveAsync(buffer, Cancelled).AsTask().WaitAsync(s_guard, Cancelled) is > 0 and var more)
                got += more;
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
        {
        }

        Assert.InRange(got, 1, Size - 1);
        Same(Bytes(10), await GetAsync(server, "/files/small", HttpVersion.Version11));
        for (int i = 0; server.ConnectionCount > 0; i++)
        {
            Assert.InRange(i, 0, 300);
            await Task.Delay(100, Cancelled);
        }
    }
}
