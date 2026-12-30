using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.Files;
using Evariops.Http.Protocol;

namespace Evariops.Http.Tests.Files;

/// <summary>Files that a client has already, wholly or in part: it is sent what it lacks, and never the end of another version (RFC 9110, 13 and 14).</summary>
public sealed class ConditionsTests(ConditionsTests.Site site) : IClassFixture<ConditionsTests.Site>
{
    /// <summary>A directory whose files were left alone for long enough to have a tag and a date.</summary>
    public sealed class Site : IAsyncLifetime
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("evariops-conditions-").FullName;

        public async ValueTask InitializeAsync()
        {
            foreach ((string name, string content) in ((string, string)[])[("ten.txt", Ten), ("same.txt", Ten), ("other.txt", "9876543210"), ("empty.txt", ""), ("app.js", "plain text"), ("app.js.br", "shorter")])
            {
                await File.WriteAllTextAsync(Path.Combine(Root, name), content);
                File.SetLastWriteTimeUtc(Path.Combine(Root, name), new DateTime(2024, 5, 6, 7, 8, 9, 500, DateTimeKind.Utc));
            }

            await SettleAsync();
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Root, recursive: true);
            return default;
        }
    }

    private const string Ten = "0123456789", Date = "Mon, 06 May 2024 07:08:09 GMT", Before = "Mon, 06 May 2024 07:08:08 GMT", After = "Mon, 06 May 2024 07:08:10 GMT";

    private sealed record Answer(int Status, Dictionary<string, string> Fields, string Body)
    {
        public string? this[string name] => Fields.GetValueOrDefault(name);
    }

    /// <summary>The second in which files were written is over, for the server too.</summary>
    private static async Task SettleAsync()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        while (HttpDate.Now <= now)
            await Task.Delay(20);
    }

    private Handler FilesOf(bool isKept) => StaticFiles.Of(site.Root, new FileCache(isKept ? 1 << 20 : 0));

    private static async Task<Answer> AskAsync(Handler files, string name, string fields = "", string verb = "GET")
    {
        string text = await EngineConnection.AnswerAsync(new Router().Map(Verb.Get, "/{*path}", files), $"{verb} /{name} HTTP/1.1\r\nHost: a\r\n{fields}\r\n");
        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string[] lines = text[..end].Split("\r\n");
        return new(int.Parse(lines[0].AsSpan(9, 3), CultureInfo.InvariantCulture),
            lines[1..].Select(static line => line.Split(": ", 2)).ToDictionary(static field => field[0], static field => field[1], StringComparer.OrdinalIgnoreCase), text[(end + 4)..]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_says_which_version_it_is(bool isKept)
    {
        Handler files = FilesOf(isKept);
        Answer got = await AskAsync(files, "ten.txt"), head = await AskAsync(files, "ten.txt", verb: "HEAD");
        Assert.Equal((200, Ten), (got.Status, got.Body));
        Assert.Equal((Date, "bytes", "no-cache"), (got["last-modified"], got["accept-ranges"], got["cache-control"]));
        Assert.Matches(isKept ? "^\"[0-9a-f]{16}\"$" : "^\"[0-9a-f]+-a\"$", got["etag"]);
        got.Fields.Remove("Date");
        head.Fields.Remove("Date");
        Assert.Equal(got.Fields, head.Fields); // the same but for its body
        Assert.Equal((200, ""), (head.Status, head.Body));
    }

    /// <summary>In the fields, <c>{tag}</c> is that of the file, and the dates are its own, the second before and the one after.</summary>
    [Theory]
    [InlineData("If-None-Match: {tag}", 304)]
    [InlineData("If-None-Match: W/{tag}", 304)]
    [InlineData("If-None-Match: *", 304)]
    [InlineData("if-none-match: \"a\", \"b,c\" ,, W/\"d\", {tag}", 304)]
    [InlineData("If-None-Match: \"a\"\r\nIf-None-Match: {tag}", 304)]
    [InlineData("If-None-Match: \"a\"", 200)]
    [InlineData("If-None-Match: \"a,{tag},b\"", 200)] // that is another tag, or two and what is no list
    [InlineData("If-None-Match: ", 200)]
    [InlineData("If-None-Match: \"", 200)]
    [InlineData("If-None-Match: W/", 200)]
    [InlineData("If-None-Match: a, {tag}", 200)] // no list: it is not guessed
    [InlineData("If-Modified-Since: " + Date, 304)]
    [InlineData("If-Modified-Since: " + After, 304)]
    [InlineData("If-Modified-Since: Monday, 06-May-24 07:08:09 GMT", 304)]
    [InlineData("If-Modified-Since: Mon May  6 07:08:09 2024", 304)]
    [InlineData("If-Modified-Since: " + Before, 200)]
    [InlineData("If-Modified-Since: yesterday", 200)]
    [InlineData("If-Modified-Since: " + Date + "\r\nIf-Modified-Since: " + Date, 200)] // there may be one
    [InlineData("If-None-Match: \"a\"\r\nIf-Modified-Since: " + Date, 200)] // the tag knows better
    [InlineData("If-None-Match: {tag}\r\nIf-Modified-Since: " + Before, 304)]
    [InlineData("If-Match: {tag}", 200)]
    [InlineData("If-Match: \"a\", {tag}", 200)]
    [InlineData("If-Match: *", 200)]
    [InlineData("If-Match: \"a\"", 412)]
    [InlineData("If-Match: W/{tag}", 412)] // not sure enough
    [InlineData("If-Match: \"a\"\r\nIf-None-Match: {tag}", 412)]
    [InlineData("If-Match: {tag}\r\nIf-None-Match: {tag}", 304)]
    [InlineData("If-Unmodified-Since: " + Date, 200)]
    [InlineData("If-Unmodified-Since: " + After, 200)]
    [InlineData("If-Unmodified-Since: " + Before, 412)]
    [InlineData("If-Unmodified-Since: soon", 200)]
    [InlineData("If-Match: {tag}\r\nIf-Unmodified-Since: " + Before, 200)]
    [InlineData("If-None-Match: {tag}\r\nRange: bytes=0-1", 304)]
    [InlineData("If-Match: \"a\"\r\nRange: bytes=0-1", 412)]
    [InlineData("If-Match: {tag}\r\nRange: bytes=0-1", 206)]
    public async Task A_file_is_sent_only_if(string fields, int status)
    {
        foreach (Handler files in (Handler[])[FilesOf(isKept: true), FilesOf(isKept: false)])
        {
            string tag = (await AskAsync(files, "ten.txt"))["etag"]!;
            foreach (string verb in (string[])["GET", "HEAD"])
            {
                Answer answer = await AskAsync(files, "ten.txt", fields.Replace("{tag}", tag, StringComparison.Ordinal) + "\r\n", verb);
                Assert.Equal(verb == "HEAD" && status == 206 ? 200 : status, answer.Status);
                Assert.Equal(verb == "HEAD" ? "" : status switch { 200 => Ten, 206 => "01", _ => "" }, answer.Body);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_client_has_already_is_told_in_few_words(bool isKept)
    {
        Handler files = FilesOf(isKept);
        string tag = (await AskAsync(files, "app.js"))["etag"]!;
        Answer answer = await AskAsync(files, "app.js", $"If-None-Match: {tag}\r\n");
        Assert.Equal((304, ""), (answer.Status, answer.Body));
        Assert.Equal(["cache-control", "date", "etag", "last-modified", "vary"], answer.Fields.Keys.Select(static name => name.ToLowerInvariant()).Order());
        Assert.Equal(tag, answer["etag"]);

        string request = $"GET /app.js HTTP/1.1\r\nHost: a\r\nIf-None-Match: {tag}\r\n\r\n"; // and the connection goes on
        string both = await EngineConnection.AnswerAsync(new Router().Map(Verb.Get, "/{*path}", files), request + request);
        Assert.Equal(3, both.Split("HTTP/1.1 304 Not Modified").Length);
    }

    /// <summary>Of ten bytes, their digits. With no <paramref name="part"/>, all of them come, by a 200.</summary>
    [Theory]
    [InlineData("bytes=0-0", "0-0")]
    [InlineData("bytes=0-", "0-9")]
    [InlineData("bytes=3-5", "3-5")]
    [InlineData("bytes=9-", "9-9")]
    [InlineData("bytes=5-10", "5-9")]
    [InlineData("bytes=5-99999999999999999999999", "5-9")]
    [InlineData("bytes=0005-0000000000000000000006", "5-6")]
    [InlineData("bytes=-1", "9-9")]
    [InlineData("bytes=-10", "0-9")]
    [InlineData("bytes=-9223372036854775808", "0-9")]
    [InlineData("Bytes= 2-3 ", "2-3")]
    [InlineData("bytes=10-", "")]
    [InlineData("bytes=10-20", "")]
    [InlineData("bytes=9223372036854775807-", "")]
    [InlineData("bytes=99999999999999999999999-", "")]
    [InlineData("bytes=-0", "")]
    [InlineData("bytes=5-4", null)]
    [InlineData("bytes=0-1,3-4", null)]
    [InlineData("bytes=0-1\r\nRange: bytes=0-1", null)]
    [InlineData("bytes=-", null)]
    [InlineData("bytes=", null)]
    [InlineData("bytes=3", null)]
    [InlineData("bytes=--3", null)]
    [InlineData("bytes=+1-3", null)]
    [InlineData("bytes=1 - 3", null)]
    [InlineData("bytes=0x1-3", null)]
    [InlineData("bytes 0-3", null)]
    [InlineData("lines=0-3", null)]
    [InlineData("", null)]
    public async Task A_part_of_a_file_is_sent_alone(string range, string? part)
    {
        foreach (Handler files in (Handler[])[FilesOf(isKept: true), FilesOf(isKept: false)])
        {
            Answer answer = await AskAsync(files, "ten.txt", $"Range: {range}\r\n");
            if (part is null)
            {
                Assert.Equal((200, Ten, null), (answer.Status, answer.Body, answer["content-range"]));
            }
            else if (part.Length == 0)
            {
                Assert.Equal((416, "", "bytes */10", "0"), (answer.Status, answer.Body, answer["content-range"], answer["content-length"]));
            }
            else
            {
                string expected = Ten[(part[0] - '0')..(part[2] - '0' + 1)];
                Assert.Equal((206, expected, $"bytes {part}/10", $"{expected.Length}"), (answer.Status, answer.Body, answer["content-range"], answer["content-length"]));
                Assert.Equal((Date, "text/plain"), (answer["last-modified"], answer["content-type"]));
                Assert.NotNull(answer["etag"]);
            }

            Answer empty = await AskAsync(files, "empty.txt", $"Range: {range}\r\n");
            Assert.Equal((200, "", null), (empty.Status, empty.Body, empty["content-range"])); // of nothing, all of it
            Assert.Equal(200, (await AskAsync(files, "ten.txt", $"Range: {range}\r\n", "HEAD")).Status); // for GET alone
        }
    }

    /// <summary>The rest of a file goes to who has the beginning of the same.</summary>
    [Theory]
    [InlineData("{tag}", 206)]
    [InlineData(Date, 206)]
    [InlineData("W/{tag}", 200)]
    [InlineData("\"a\"", 200)]
    [InlineData("*", 200)]
    [InlineData(Before, 200)]
    [InlineData(After, 200)] // it is the date of the file or it is not
    [InlineData("", 200)]
    [InlineData("{tag}\r\nIf-Range: {tag}", 200)]
    public async Task The_rest_is_that_of_the_same_version(string value, int status)
    {
        foreach (Handler files in (Handler[])[FilesOf(isKept: true), FilesOf(isKept: false)])
        {
            string tag = (await AskAsync(files, "ten.txt"))["etag"]!;
            Answer answer = await AskAsync(files, "ten.txt", $"Range: bytes=7-\r\nIf-Range: {value.Replace("{tag}", tag, StringComparison.Ordinal)}\r\n");
            Assert.Equal((status, status == 206 ? "789" : Ten), (answer.Status, answer.Body));
        }
    }

    [Fact]
    public async Task What_is_not_there_is_not_there_under_any_condition()
    {
        foreach (string fields in (string[])["If-None-Match: *", "If-Match: *", "Range: bytes=0-1"])
            Assert.Equal(404, (await AskAsync(FilesOf(isKept: true), "none.txt", fields + "\r\n")).Status);
    }

    /// <summary>An image of a container may give one date to all that it has: two versions of the same length would then be taken for one.</summary>
    [Fact]
    public async Task The_tag_of_a_file_that_is_kept_is_that_of_its_bytes()
    {
        Handler files = FilesOf(isKept: true);
        string tag = (await AskAsync(files, "ten.txt"))["etag"]!;
        Assert.Equal(tag, (await AskAsync(files, "same.txt"))["etag"]);
        Assert.NotEqual(tag, (await AskAsync(files, "other.txt"))["etag"]);
        Assert.Equal(tag, (await AskAsync(FilesOf(isKept: true), "ten.txt"))["etag"]);
    }

    /// <summary>The variant is another file: its tag and its parts are its own.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_variant_is_another_version(bool isKept)
    {
        Handler files = FilesOf(isKept);
        const string Brotli = "Accept-Encoding: br\r\n";
        string plain = (await AskAsync(files, "app.js"))["etag"]!, compressed = (await AskAsync(files, "app.js", Brotli))["etag"]!;
        Assert.NotEqual(plain, compressed);
        Assert.Equal(200, (await AskAsync(files, "app.js", $"{Brotli}If-None-Match: {plain}\r\n")).Status);
        Assert.Equal(304, (await AskAsync(files, "app.js", $"{Brotli}If-None-Match: {compressed}\r\n")).Status);
        Answer part = await AskAsync(files, "app.js", Brotli + "Range: bytes=-2\r\n");
        Assert.Equal((206, "er", "bytes 5-6/7", "br", "accept-encoding"), (part.Status, part.Body, part["content-range"], part["content-encoding"], part["vary"]));
    }

    /// <summary>Within the second in which it was written, a file may be written again, and have the same date.</summary>
    [Fact]
    public async Task A_file_that_was_just_written_has_no_date_yet()
    {
        string path = Path.Combine(site.Root, "new.txt");
        for (int time = 0; ; time++)
        {
            await SettleAsync(); // a second has just begun
            long second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await File.WriteAllTextAsync(path, Ten, TestContext.Current.CancellationToken);
            Answer kept = await AskAsync(FilesOf(isKept: true), "new.txt"), other = await AskAsync(FilesOf(isKept: false), "new.txt");
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() != second && time < 5)
                continue; // it took more than that second
            Assert.Equal((200, null, 200, null, null), (kept.Status, kept["last-modified"], other.Status, other["last-modified"], other["etag"]));
            Assert.NotNull(kept["etag"]); // that is of its bytes, whenever they were written
            break;
        }

        await SettleAsync();
        Answer settled = await AskAsync(FilesOf(isKept: false), "new.txt");
        Assert.NotNull(settled["last-modified"]);
        Assert.NotNull(settled["etag"]);
    }

    [DllImport("libc")]
    private static extern unsafe int utimensat(int directory, byte* path, long* times, int flags);

    /// <summary>Whatever the date of a file is, it is served; and no response says that it is of a time to come.</summary>
    [Theory]
    [InlineData(4_102_444_800, null)] // 2100
    [InlineData(300_000_000_000, null)] // past the year 9999
    [InlineData(0, "Thu, 01 Jan 1970 00:00:00 GMT")]
    [InlineData(-1, "Wed, 31 Dec 1969 23:59:59 GMT")]
    public async Task A_file_may_have_any_date(long time, string? expected)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || time < DateTimeOffset.MaxValue.ToUnixTimeSeconds(), "No file has that date by .NET.");
        string path = Path.Combine(site.Root, $"at{time}.txt");
        await File.WriteAllTextAsync(path, Ten, TestContext.Current.CancellationToken);
        Assert.Equal(0, SetTime(path, time));
        Assert.True(FileIdentity.TryRead(FileNames.KeyOf(path), out FileIdentity identity));
        Assert.SkipUnless(identity.Modified == time, "The file system here has no such date.");
        await SettleAsync();
        foreach (Handler files in (Handler[])[FilesOf(isKept: true), FilesOf(isKept: false)])
        {
            Answer answer = await AskAsync(files, $"at{time}.txt");
            Assert.Equal((200, Ten, expected), (answer.Status, answer.Body, answer["last-modified"]));
            Assert.Equal(304, (await AskAsync(files, $"at{time}.txt", $"If-None-Match: {answer["etag"]}\r\n")).Status);
        }

        static unsafe int SetTime(string path, long time)
        {
            if (!OperatingSystem.IsLinux())
            {
                File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
                return 0;
            }

            long* times = stackalloc long[] { time, 0, time, 0 };
            fixed (byte* name = Encoding.UTF8.GetBytes(path + "\0"))
                return utimensat(-100, name, times, 0);
        }
    }

    [Fact]
    public async Task An_application_says_how_long_files_are_good_for()
    {
        const string Forever = "public, max-age=31536000, immutable";
        Router router = new Router().MapFiles("/a", site.Root, cacheControl: Forever).MapFiles("/b", site.Root, cacheControl: null);
        Assert.Contains($"cache-control: {Forever}\r\n", await EngineConnection.AnswerAsync(router, "GET /a/ten.txt HTTP/1.1\r\nHost: a\r\n\r\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("cache-control", await EngineConnection.AnswerAsync(router, "GET /b/ten.txt HTTP/1.1\r\nHost: a\r\n\r\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("cache-control", await EngineConnection.AnswerAsync(router, "GET /a/none.txt HTTP/1.1\r\nHost: a\r\n\r\n"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => StaticFiles.Of(site.Root, cacheControl: "no-cache\r\nset-cookie: a"));
    }

    /// <summary>XXH64 of bytes that go by 31 from 7 on, as System.IO.Hashing has it.</summary>
    [Theory]
    [InlineData(0, 0xEF46DB3751D8E999)]
    [InlineData(1, 0xA96C7F0CE858BBB7)]
    [InlineData(4, 0xC60D15B1E3FF8F04)]
    [InlineData(8, 0x3DA5C7AA269683E0)]
    [InlineData(31, 0x4A74F3A1A39AD4A1)]
    [InlineData(32, 0x8D57D6A4671CC43D)]
    [InlineData(100, 0xEFA0AD2D3E70C151)]
    [InlineData(1000, 0x99594F4828043D35)]
    public void The_hash_is_XXH64(int length, ulong hash) => Assert.Equal(hash, ContentHash.Of([.. Enumerable.Range(0, length).Select(static i => (byte)(i * 31 + 7))]));

    /// <summary>The examples of RFC 9110, 5.6.7.</summary>
    [Theory]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT", 784_111_777L)]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT", 784_111_777L)]
    [InlineData("Sun Nov  6 08:49:37 1994", 784_111_777L)]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT ", null)]
    [InlineData("Sun, 06 Nov 1994 08:49:37", null)]
    [InlineData("Sun, 31 Feb 1994 08:49:37 GMT", null)]
    [InlineData("784111777", null)]
    [InlineData("", null)]
    [InlineData("Wednesday, 09-November-1994 08:49:37 GMT+0000 and more", null)]
    public void A_date_has_three_forms(string text, long? time)
    {
        Assert.Equal(time is not null, HttpDate.TryRead(Encoding.ASCII.GetBytes(text), out long read));
        Assert.Equal(time ?? 0, read);
    }
}
