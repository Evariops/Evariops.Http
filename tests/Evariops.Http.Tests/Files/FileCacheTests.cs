using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What the cache gives is what the disk has, whatever happened to the file; and it holds no more than it was told to.</summary>
public sealed class FileCacheTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string? Read(FileCache cache, string path) =>
        cache.Find(Encoding.UTF8.GetBytes(path), mayWait: true, out ReadOnlyMemory<byte> contents) == FileCache.Found.Contents ? Encoding.UTF8.GetString(contents.Span) : null;

    private string PathOf(string name) => Path.Combine(_directory, name);

    /// <summary>Files of so many bytes, left alone for long enough to be kept.</summary>
    private async Task<string[]> MakeAsync(int size, params string[] names)
    {
        string[] paths = [.. names.Select(PathOf)];
        for (int i = 0; i < paths.Length; i++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(paths[i])!);
            await File.WriteAllTextAsync(paths[i], new string((char)('a' + i % 26), size), TestContext.Current.CancellationToken);
        }

        await SettleAsync();
        return paths;
    }

    private static Task SettleAsync() => Task.Delay(250, TestContext.Current.CancellationToken);

    private static bool Has(FileCache cache, string path)
    {
        (long hits, long misses) = (cache.Hits, cache.Misses);
        Read(cache, path);
        Assert.Equal(1, cache.Hits - hits + cache.Misses - misses);
        return cache.Hits > hits;
    }

    [Fact]
    public async Task A_file_is_kept_then_read_again_once_it_was_replaced()
    {
        string path = PathOf("a"), other = PathOf("b");
        File.WriteAllText(path, "before");
        await SettleAsync();
        var cache = new FileCache();
        Assert.Equal("before", Read(cache, path));
        Assert.Equal("before", Read(cache, path));
        Assert.Equal((1, 1, 1), (cache.Hits, cache.Misses, cache.Count));
        long held = cache.HeldBytes;
        Assert.InRange(held, 6, 1024);
        File.WriteAllText(other, "after!");
        File.Move(other, path, overwrite: true);
        await SettleAsync();
        Assert.Equal("after!", Read(cache, path));
        Assert.Equal((1, 2, 1), (cache.Hits, cache.Misses, cache.Count));
        Assert.Equal(held, cache.HeldBytes); // the former one is gone
        Assert.Equal(0, cache.Evictions);
    }

    [Fact]
    public void What_is_no_file_is_not_given()
    {
        var cache = new FileCache();
        Assert.Null(Read(cache, _directory));
        Assert.Null(Read(cache, PathOf("none")));
        Assert.Null(Read(cache, ""));
        Assert.Equal((0, 0), (cache.Hits, cache.Misses));
    }

    [Fact]
    public async Task One_that_nobody_has_asked_for_since_the_longest_time_leaves_first()
    {
        string[] paths = await MakeAsync(10_000, "a", "b", "c", "d");
        var cache = new FileCache(capacity: 35_000);
        foreach (string path in paths[..3])
            Read(cache, path);

        Read(cache, paths[0]); // the oldest is asked for again
        Read(cache, paths[3]);
        Assert.Equal((3, 1), (cache.Count, cache.Evictions));
        Assert.True(Has(cache, paths[0]));
        Assert.True(Has(cache, paths[2]));
        Assert.True(Has(cache, paths[3]));
        Assert.False(Has(cache, paths[1]));
    }

    [Fact]
    public async Task It_never_holds_more_than_it_was_told_to()
    {
        string[] paths = await MakeAsync(1000, [.. Enumerable.Range(0, 100).Select(static n => $"{n}")]);
        var cache = new FileCache(capacity: 20_000);
        for (int i = 0; i < 300; i++)
        {
            Assert.NotNull(Read(cache, paths[i * 7 % paths.Length]));
            Assert.InRange(cache.HeldBytes, 1, 20_000);
        }

        Assert.InRange(cache.Count, 10, 19);
        Assert.Equal(cache.Misses, cache.Evictions + cache.Count);
    }

    [Fact]
    public async Task Files_without_a_byte_take_room_too()
    {
        string[] paths = await MakeAsync(0, [.. Enumerable.Range(0, 100).Select(static n => $"{n}")]);
        var cache = new FileCache(capacity: 10_000);
        foreach (string path in paths)
            Assert.Equal("", Read(cache, path));
        Assert.InRange(cache.Count, 1, 40);
        Assert.InRange(cache.HeldBytes, 1, 10_000);
    }

    [Fact]
    public async Task What_is_too_large_is_left_to_who_asks()
    {
        string[] paths = await MakeAsync(1001, "a");
        foreach (FileCache cache in (FileCache[])[new(mostPerFile: 1000), new(capacity: 1001), new(capacity: 0)])
        {
            Assert.Equal(FileCache.Found.File, cache.Find(Encoding.UTF8.GetBytes(paths[0]), mayWait: true, out _));
            Assert.Equal((0, 0, 0), (cache.Count, cache.HeldBytes, cache.Misses));
        }

        Assert.NotNull(Read(new FileCache(mostPerFile: 1001), paths[0]));
    }

    [Fact]
    public async Task Less_room_makes_the_oldest_leave_at_once()
    {
        string[] paths = await MakeAsync(10_000, "a", "b", "c");
        var cache = new FileCache();
        foreach (string path in paths)
            Read(cache, path);

        cache.Capacity = 15_000;
        Assert.Equal((1, 2), (cache.Count, cache.Evictions));
        Assert.True(Has(cache, paths[2]));
        cache.Capacity = 0;
        Assert.Equal((0, 0), (cache.Count, cache.HeldBytes));
        cache.Capacity = 100_000;
        Assert.False(Has(cache, paths[2]));
        Assert.True(Has(cache, paths[2]));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.Capacity = -1);
    }

    [Fact]
    public async Task A_directory_is_there_before_it_is_asked_for()
    {
        string[] paths = await MakeAsync(100, "a", ".hidden", "sub/b", "sub/deeper/c");
        File.CreateSymbolicLink(PathOf("link"), paths[0]);
        Directory.CreateSymbolicLink(PathOf("sub/again"), _directory); // it has itself below it
        var cache = new FileCache();
        Assert.Equal(5, cache.Preload(_directory + "/"));
        Assert.Equal(5, cache.Preload(_directory)); // they are there
        Assert.Equal((5, 0, 0), (cache.Count, cache.Hits, cache.Misses));
        foreach (string path in (string[])[.. paths, PathOf("link")])
            Assert.True(Has(cache, path));
        Assert.Equal(1, new FileCache().Preload(paths[2]));
        Assert.Throws<FileNotFoundException>(() => cache.Preload(PathOf("none")));
    }

    [Fact]
    public async Task Nothing_leaves_for_what_nobody_asked_for_yet()
    {
        string[] paths = await MakeAsync(10_000, "wanted", "sub/a", "sub/b", "sub/c");
        var cache = new FileCache(capacity: 25_000);
        Read(cache, paths[0]);
        Assert.Equal(1, cache.Preload(PathOf("sub")));
        Assert.Equal((2, 0), (cache.Count, cache.Evictions));
        Assert.True(Has(cache, paths[0]));
        Assert.Equal(0, new FileCache(mostPerFile: 100).Preload(_directory));
    }

    [Fact]
    public async Task What_is_given_up_is_read_again_and_what_was_given_stays()
    {
        string[] paths = await MakeAsync(100, "a", "b", "c");
        var cache = new FileCache();
        cache.Find(Encoding.UTF8.GetBytes(paths[0]), mayWait: true, out ReadOnlyMemory<byte> given);
        Read(cache, paths[1]);
        Read(cache, paths[2]);
        Assert.True(cache.Remove(paths[0]));
        Assert.False(cache.Remove(paths[0]));
        Assert.Equal(2, cache.Count);
        cache.Clear();
        Assert.Equal((0, 0, 0), (cache.Count, cache.HeldBytes, cache.Evictions));
        Assert.Equal(new string('a', 100), Encoding.UTF8.GetString(given.Span));
        Assert.False(Has(cache, paths[1]));
        Assert.True(Has(cache, paths[1]));
    }

    [Fact]
    public async Task Threads_that_read_while_it_is_changed_get_the_right_file()
    {
        const int Count = 60;
        string[] paths = await MakeAsync(500, [.. Enumerable.Range(0, Count).Select(static n => $"{n}")]);
        var cache = new FileCache(capacity: 20_000);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task[] readers = [.. Enumerable.Range(0, 4).Select(seed => Task.Run(() =>
        {
            var random = new Random(seed);
            for (int n = 0; n < 20_000; n++)
            {
                int which = random.Next(4) == 0 ? random.Next(Count) : random.Next(10);
                string? read = Read(cache, paths[which]);
                if (read is null || read.Length != 500 || read.AsSpan().ContainsAnyExcept((char)('a' + which % 26)))
                    Assert.Fail($"{which}: {read}");
            }
        }, stop.Token))];
        Task changer = Task.Run(async () =>
        {
            for (int n = 0; !stop.IsCancellationRequested; n++)
            {
                cache.Capacity = n % 2 == 0 ? 5_000 : 20_000;
                cache.Remove(paths[n % Count]);
                if (n % 50 == 0)
                    cache.Clear();
                await Task.Yield();
            }
        }, stop.Token);
        await Task.WhenAll(readers);
        await stop.CancelAsync();
        await changer;
        cache.Capacity = 20_000;
        Assert.InRange(cache.HeldBytes, 0, 20_000);
        cache.Clear();
        Assert.Equal((0, 0), (cache.Count, cache.HeldBytes)); // what came in is what went out
        Assert.InRange(cache.Hits + cache.Misses, 79_000, 80_000); // two threads may count as one now and then
    }

    /// <summary>A thread that serves others asks without waiting, and nothing of the file is in memory for it.</summary>
    [Fact]
    public async Task What_a_disk_has_to_bring_is_said_to_who_may_not_wait()
    {
        string[] paths = await MakeAsync(900_000, "a"); // of a file system in memory: it does not say what it has, and is taken as a disk is
        byte[] name = Encoding.UTF8.GetBytes(paths[0]);
        Assert.SkipUnless(new DriveInfo(paths[0]).DriveFormat == "tmpfs", "Here it is on a disk, which may have it in memory.");
        var cache = new FileCache();
        Assert.Equal(FileCache.Found.OnDisk, cache.Find(name, mayWait: false, out _));
        Assert.Equal((0, 0), (cache.Count, cache.Misses));
        Assert.Equal(FileCache.Found.Contents, cache.Find(name, mayWait: true, out _));
        Assert.Equal(FileCache.Found.Contents, cache.Find(name, mayWait: false, out _));
        Assert.Equal((1, 1, 1), (cache.Count, cache.Misses, cache.Hits));
    }
}
