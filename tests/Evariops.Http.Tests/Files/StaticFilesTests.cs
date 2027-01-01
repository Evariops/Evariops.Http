using System.Globalization;
using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>Which file a path names, and that no way to write it goes around the routes.</summary>
public sealed class StaticFilesTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-files-").FullName;
    private readonly Router _router;

    public StaticFilesTests()
    {
        string files = Path.Combine(_directory, "files");
        Directory.CreateDirectory(Path.Combine(files, "private"));
        File.WriteAllText(Path.Combine(_directory, "secret"), "outside");
        foreach (string name in (string[])["page", "a b", "é", "100%", ".hidden", "private/secret"])
            File.WriteAllText(Path.Combine(files, name), name);
        _router = new Router()
            .Map(Verb.Get, "/files/private/{*rest}", static exchange =>
            {
                exchange.Response.SendStatus(403);
                return default;
            })
            .Map(Verb.Get, "/files/{*rest}", StaticFiles.Of(files));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private async Task<int> StatusOfAsync(string path) =>
        int.Parse((await EngineConnection.AnswerAsync(_router, $"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n")).AsSpan(9, 3), CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("/files/page")]
    [InlineData("/files/p%61ge")]
    [InlineData("/files/x/../page")]
    [InlineData("/files/a%20b")]
    [InlineData("/files/%c3%a9")]
    [InlineData("/files/100%25")]
    [InlineData("/files/.hidden")]
    public async Task A_file_is_served_by_its_name(string path) => Assert.Equal(200, await StatusOfAsync(path));

    [Theory]
    [InlineData("/files/private/secret")]
    [InlineData("/files/%70rivate/secret")]
    [InlineData("/files/./private/secret")]
    [InlineData("/files/%2E/private/secret")]
    [InlineData("/files/x/../private/secret")]
    [InlineData("/files/x/%2e%2e/private/secret")]
    [InlineData("/files/../files/private/secret")]
    public async Task A_route_before_the_files_is_not_gone_around(string path) => Assert.Equal(403, await StatusOfAsync(path));

    [Theory]
    [InlineData("/files/private%2Fsecret")]
    [InlineData("/files/private%2fsecret")]
    [InlineData("/files/x%2F..%2Fprivate%2Fsecret")]
    [InlineData("/files//private/secret")]
    [InlineData("/files/../secret")]
    [InlineData("/files/%2e%2e/secret")]
    [InlineData("/files/..%2Fsecret")]
    [InlineData("/files/%2e%2e%2fsecret")]
    [InlineData("/files/..%5Csecret")]
    [InlineData("/files/page%00")]
    [InlineData("/files/")]
    public async Task What_names_no_file_is_not_found(string path) => Assert.Equal(404, await StatusOfAsync(path));

    /// <summary>
    /// The disk is asked once for all the requests that had come by then, and a request may have changed it since, that the same client sent before: it sees what that one has done, though all of them came together. So does a
    /// handler that writes a file and has it sent.
    /// </summary>
    [Fact]
    public async Task A_request_sees_what_those_before_it_did()
    {
        string directory = Path.Combine(_directory, "files"), path = Path.Combine(directory, "page");
        Handler files = StaticFiles.Of(directory);
        Router router = new Router().Map(Verb.Get, "/f/{*rest}", files)
            .MapPut("/f/{*rest}", x => { File.WriteAllText(path, "put"); x.Response.SendStatus(204); })
            .Map(Verb.Get, "/made/{*rest}", x => { File.WriteAllText(path, "made"); return files(x); });
        await Task.Delay(250, TestContext.Current.CancellationToken); // it is kept from the first time on
        var connection = new EngineConnection(router) { CameBefore = System.Diagnostics.Stopwatch.GetTimestamp() };
        Assert.Equal("page", await AskAsync("GET /f/page"));
        File.WriteAllText(path, "changed"); // by somebody else, since the requests came: they may be given either
        Assert.Equal("page", await AskAsync("GET /f/page"));
        Assert.Equal("page|page||put|put", await AskAsync("GET /f/page", "GET /f/page", "PUT /f/page", "GET /f/page", "GET /f/page"));
        File.WriteAllText(path, "later");
        Assert.Equal("later", await AskAsync("GET /f/page")); // as long as nothing says that it came after
        await Task.Delay(250, TestContext.Current.CancellationToken);
        connection.CameBefore = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Equal("later|later", await AskAsync("GET /f/page", "GET /f/page"));
        File.WriteAllText(path, "changed");
        Assert.Equal("later|made", await AskAsync("GET /f/page", "GET /made/page"));

        async Task<string> AskAsync(params string[] requests)
        {
            await connection.SendAsync(string.Concat(requests.Select(static r => $"{r} HTTP/1.1\r\nHost: a\r\n\r\n")));
            return string.Join('|', Encoding.UTF8.GetString(connection.TakeAnswer()).Split("HTTP/1.1 ")[1..].Select(static r => r[(r.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]));
        }
    }

    private static Task<string> AnswerAsync(Handler files, string path, string fields = "") =>
        EngineConnection.AnswerAsync(new Router().Map(Verb.Get, "/f/{*rest}", files), $"GET /f/{path} HTTP/1.1\r\nHost: a\r\n{fields}\r\n");

    [Fact]
    public async Task Directories_may_share_a_cache_that_was_filled_before()
    {
        string one = Path.Combine(_directory, "files"), other = Path.Combine(_directory, "files", "private");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        var cache = new FileCache();
        Assert.Equal(6, cache.Preload(one));
        Assert.EndsWith("page", await AnswerAsync(StaticFiles.Of(one, cache), "page"), StringComparison.Ordinal);
        Assert.EndsWith("private/secret", await AnswerAsync(StaticFiles.Of(other + "/", cache), "secret"), StringComparison.Ordinal);
        Assert.Equal((2, 0, 6), (cache.Hits, cache.Misses, cache.Count));
    }

    [Theory]
    [InlineData(1 << 20)]
    [InlineData(0)]
    public async Task A_variant_goes_to_who_takes_it_whether_it_is_kept_or_not(long capacity)
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "app.js"), "plain", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "app.js.br"), "short", TestContext.Current.CancellationToken);
        Handler files = StaticFiles.Of(_directory, new FileCache(capacity));
        string compressed = await AnswerAsync(files, "app.js", "Accept-Encoding: gzip, br\r\n"), plain = await AnswerAsync(files, "app.js");
        Assert.EndsWith("short", compressed, StringComparison.Ordinal);
        Assert.Contains("content-encoding: br", compressed, StringComparison.Ordinal);
        Assert.EndsWith("plain", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("content-encoding", plain, StringComparison.Ordinal);
        foreach (string answer in (string[])[compressed, plain])
        {
            Assert.Contains("vary: accept-encoding", answer, StringComparison.Ordinal);
            Assert.Contains("Content-Type: text/javascript", answer, StringComparison.Ordinal);
        }

        Assert.StartsWith("HTTP/1.1 404", await AnswerAsync(files, "none.js", "Accept-Encoding: br\r\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_variant_that_cannot_be_read_is_done_without()
    {
        Assert.SkipWhen(OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess, "Whoever is root reads everything.");
        await File.WriteAllTextAsync(Path.Combine(_directory, "app.js"), "plain", TestContext.Current.CancellationToken);
        string variant = Path.Combine(_directory, "app.js.br");
        await File.WriteAllTextAsync(variant, "short", TestContext.Current.CancellationToken);
        using FileStream? held = OperatingSystem.IsWindows() ? File.Open(variant, FileMode.Open, FileAccess.Read, FileShare.None) : null; // by somebody who lets nobody else have it
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(variant, UnixFileMode.None);
        string answer = await AnswerAsync(StaticFiles.Of(_directory), "app.js", "Accept-Encoding: br\r\n");
        Assert.StartsWith("HTTP/1.1 200", answer, StringComparison.Ordinal);
        Assert.EndsWith("plain", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("content-encoding", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_was_removed_or_replaced_is_not_served_as_it_was()
    {
        string path = Path.Combine(_directory, "files", "page");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Handler files = StaticFiles.Of(Path.Combine(_directory, "files"));
        Assert.EndsWith("page", await AnswerAsync(files, "page"), StringComparison.Ordinal);
        await File.WriteAllBytesAsync(path, Encoding.ASCII.GetBytes("other"), TestContext.Current.CancellationToken);
        Assert.EndsWith("other", await AnswerAsync(files, "page"), StringComparison.Ordinal);
        File.Delete(path);
        Assert.StartsWith("HTTP/1.1 404", await AnswerAsync(files, "page"), StringComparison.Ordinal);
    }
}
