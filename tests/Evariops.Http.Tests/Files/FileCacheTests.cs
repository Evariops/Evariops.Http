using System.Diagnostics;
using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What the cache gives is what the disk has, whatever happened to the file; and it holds no more than it was told to.</summary>
public sealed class FileCacheTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string? Read(FileCache cache, string path) =>
        cache.Find(FileNames.KeyOf(path), default, long.MaxValue, mayWait: true, out KeptFile? file) == FileCache.Found.Contents ? Encoding.UTF8.GetString(file!.Contents) : null;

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
        Disk.Move(other, path);
        await SettleAsync();
        Assert.Equal("after!", Read(cache, path));
        Assert.Equal((1, 2, 1), (cache.Hits, cache.Misses, cache.Count));
        Assert.Equal(held, cache.HeldBytes); // the former one is gone
        Assert.Equal(0, cache.Evictions);
    }

    /// <summary>The disk is asked once for all who had asked by then: they have what it had while they waited, and whoever asks after that has what it has now.</summary>
    [Fact]
    public async Task What_the_disk_had_is_for_who_had_asked_by_then()
    {
        string path = (await MakeAsync(3, "a"))[0], variant = path + ".br";
        var cache = new FileCache();
        long first = Stopwatch.GetTimestamp();
        Assert.Equal("aaa", Ask(path, first));
        Assert.Null(Ask(variant, first));
        long second = Stopwatch.GetTimestamp();
        File.WriteAllText(path, "changed");
        File.WriteAllText(variant, "smaller");
        Assert.Equal("aaa", Ask(path, first));
        Assert.Null(Ask(variant, first));
        Assert.Equal("changed", Ask(path, second));
        Assert.Equal("smaller", Ask(variant, second));

        await SettleAsync();
        long third = Stopwatch.GetTimestamp();
        Assert.Equal("changed", Ask(path, third));
        Assert.Equal("smaller", Ask(variant, third));
        third = Stopwatch.GetTimestamp();
        Assert.Equal("changed", Ask(path, third)); // it is kept by now, and the disk is asked whether it is still so
        Assert.Equal("smaller", Ask(variant, third));
        long fourth = Stopwatch.GetTimestamp();
        File.Delete(path);
        File.Delete(variant);
        Assert.Equal("changed", Ask(path, third));
        Assert.Equal("smaller", Ask(variant, third));
        Assert.Null(Ask(path, fourth));
        Assert.Null(Ask(variant, fourth));
        Assert.Null(Ask(path, long.MaxValue)); // nobody knows when

        string? Ask(string name, long cameBefore) =>
            cache.Find(FileNames.KeyOf(name), name == variant ? FileNames.KeyOf(path) : default, cameBefore, mayWait: true, out KeptFile? file) == FileCache.Found.Contents ? Encoding.UTF8.GetString(file!.Contents) : null;
    }

    /// <summary>The same length, and the times put back: only which file it is tells, or the time of the change itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_hides_is_seen(bool isReplaced)
    {
        string[] paths = await MakeAsync(1000, "a", "b");
        DateTime written = File.GetLastWriteTimeUtc(paths[0]);
        var cache = new FileCache();
        cache.Find(FileNames.KeyOf(paths[0]), default, long.MaxValue, mayWait: true, out KeptFile? held);
        if (isReplaced)
        {
            File.SetLastWriteTimeUtc(paths[1], written);
            Disk.Move(paths[1], paths[0]);
        }
        else
        {
            File.WriteAllText(paths[0], new string('b', 1000));
            File.SetLastWriteTimeUtc(paths[0], written);
        }

        Assert.Equal(new string('b', 1000), Read(cache, paths[0]));
        Assert.Equal(new string('a', 1000), Encoding.UTF8.GetString(held!.Contents)); // a response that is being sent goes on as it began
    }

    /// <summary>Written again and again within one step of the clock that files are dated with, a file looks the same.</summary>
    [Fact]
    public void A_file_that_keeps_changing_is_never_given_as_it_was()
    {
        var cache = new FileCache();
        for (int i = 0; i < 2000; i++)
        {
            File.WriteAllText(PathOf("a"), $"{i:D8}");
            Assert.Equal($"{i:D8}", Read(cache, PathOf("a")));
        }
    }

    /// <summary>Whoever reads it gets one or the other, whole.</summary>
    [Fact]
    public async Task Threads_that_read_while_a_file_is_replaced_get_one_or_the_other()
    {
        const int Count = 20, Size = 4096;
        string[] paths = await MakeAsync(Size, [.. Enumerable.Range(0, Count).Select(static n => $"{n}")]);
        var cache = new FileCache(capacity: 12 * Size);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        over.CancelAfter(TimeSpan.FromSeconds(1));
        Task replacing = Task.Factory.StartNew(() =>
        {
            for (int n = 0; !over.IsCancellationRequested; n++)
            {
                File.WriteAllText(PathOf("next"), new string((char)('A' + n % 26), Size));
                Disk.Move(PathOf("next"), paths[0]);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(first => Task.Factory.StartNew(() =>
        {
            for (int n = first; !over.IsCancellationRequested; n = (n + 1) % Count)
            {
                string read = Read(cache, paths[n]) ?? "";
                if (read.Length != Size || read.AsSpan().ContainsAnyExcept(read[0]) || (n > 0 && read[0] != (char)('a' + n % 26)))
                    Assert.Fail($"{n}: {read}");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        await replacing;
    }

    [Fact]
    public void What_is_no_file_is_not_given()
    {
        var cache = new FileCache();
        Assert.Null(Read(cache, _directory));
        Assert.Null(Read(cache, PathOf("none")));
        Assert.Equal(FileCache.Found.Nothing, cache.Find([], default, long.MaxValue, mayWait: true, out _));
        File.WriteAllText(PathOf("file"), "file");
        Assert.Null(Read(cache, PathOf("file") + "/below"));
        Assert.Null(Read(cache, "/" + new string('a', 10_000)));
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
            Assert.Equal(FileCache.Found.File, cache.Find(FileNames.KeyOf(paths[0]), default, long.MaxValue, mayWait: true, out _));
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

    /// <summary>What a file was does not keep out what it is, which is larger.</summary>
    [Fact]
    public async Task A_file_has_the_room_of_what_it_was()
    {
        string[] paths = await MakeAsync(10_000, "a", "b");
        var cache = new FileCache(capacity: 25_000);
        Assert.Equal(2, cache.Preload(_directory));
        await File.WriteAllBytesAsync(paths[0], new byte[13_000], TestContext.Current.CancellationToken);
        await SettleAsync();
        Assert.Equal(1, cache.Preload(paths[0]));
        Assert.Equal((2, 0), (cache.Count, cache.Evictions));
        await File.WriteAllBytesAsync(paths[0], new byte[20_000], TestContext.Current.CancellationToken);
        await SettleAsync();
        Assert.Equal(0, cache.Preload(paths[0])); // there is none for so much
        Assert.Equal(1, cache.Count);
        Assert.InRange(cache.HeldBytes, 10_000, 11_000);
    }

    [Fact]
    public async Task What_is_given_up_is_read_again_and_what_was_given_stays()
    {
        string[] paths = await MakeAsync(100, "a", "b", "c");
        var cache = new FileCache();
        cache.Find(FileNames.KeyOf(paths[0]), default, long.MaxValue, mayWait: true, out KeptFile? given);
        Read(cache, paths[1]);
        Read(cache, paths[2]);
        Assert.True(cache.Remove(paths[0]));
        Assert.False(cache.Remove(paths[0]));
        Assert.Equal(2, cache.Count);
        cache.Clear();
        Assert.Equal((0, 0, 0), (cache.Count, cache.HeldBytes, cache.Evictions));
        Assert.Equal(new string('a', 100), Encoding.UTF8.GetString(given!.Contents));
        Assert.False(Has(cache, paths[1]));
        Assert.True(Has(cache, paths[1]));
    }

    [Fact]
    public async Task Threads_that_read_while_it_is_changed_get_the_right_file()
    {
        const int Count = 60, Readers = 4;
        string[] paths = await MakeAsync(500, [.. Enumerable.Range(0, Count).Select(static n => $"{n}")]);
        var cache = new FileCache(capacity: 20_000);
        bool isOver = false;
        using var all = new Barrier(Readers + 2);
        Task[] readers = [.. Enumerable.Range(0, Readers).Select(seed => OnItsOwn(() =>
        {
            all.SignalAndWait(TestContext.Current.CancellationToken);
            var random = new Random(seed);
            for (int n = 0; n < 20_000; n++)
            {
                int which = random.Next(4) == 0 ? random.Next(Count) : random.Next(10);
                string? read = Read(cache, paths[which]);
                if (read is null || read.Length != 500 || read.AsSpan().ContainsAnyExcept((char)('a' + which % 26)))
                    Assert.Fail($"{which}: {read}");
            }
        }))];
        Task changer = OnItsOwn(() =>
        {
            all.SignalAndWait(TestContext.Current.CancellationToken);
            for (int n = 0; !Volatile.Read(ref isOver); n++)
            {
                cache.Capacity = n % 2 == 0 ? 5_000 : 20_000;
                cache.Remove(paths[n % Count]);
                if (n % 50 == 0)
                    cache.Clear();
                Thread.Yield();
            }
        });
        Task preloader = OnItsOwn(() =>
        {
            all.SignalAndWait(TestContext.Current.CancellationToken);
            for (int n = 0; !Volatile.Read(ref isOver); n++)
            {
                cache.Preload(paths[n * 7 % Count]);
                Assert.InRange(cache.HeldBytes, 0, 20_000); // at any time
            }
        });
        try
        {
            await Task.WhenAll(readers);
        }
        finally
        {
            Volatile.Write(ref isOver, true);
        }

        await changer;
        await preloader;
        cache.Capacity = 20_000;
        Assert.InRange(cache.HeldBytes, 0, 20_000);
        cache.Clear();
        Assert.Equal((0, 0), (cache.Count, cache.HeldBytes)); // what came in is what went out
        Assert.InRange(cache.Hits + cache.Misses, 79_000, 80_000); // two threads may count as one now and then

        static Task OnItsOwn(Action does) => Task.Factory.StartNew(does, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); // the pool may have as many as there are processors, and all would read
    }

    /// <summary>However many want a file at once, one reads it: the others are told when he has, and find it. No thread waits for that.</summary>
    [Theory]
    [InlineData(900_000, 6, 1)]
    [InlineData(1, 200, 5)] // so small that one may have read it between two looks of another
    public async Task What_somebody_reads_is_read_once(int size, int count, int times)
    {
        byte[][] names = [.. (await MakeAsync(size, [.. Enumerable.Range(0, count).Select(static n => $"{n}")])).Select(FileNames.KeyOf)];
        int joined = 0;
        for (int i = 0; i < 100 && joined == 0; i++) // it may be that nobody came while another was reading
            joined = await ReadAtOnceAsync(names, size, times);
        Assert.InRange(joined, 1, int.MaxValue);
    }

    /// <summary>Has several threads ask for the same file at the same time, one after the other. Gives how many times one of them was told that another was reading it.</summary>
    private static async Task<int> ReadAtOnceAsync(byte[][] names, int size, int times)
    {
        const int Threads = 8;
        int count = names.Length, joined = 0, wrong = 0;
        var cache = new FileCache();
        using var all = new Barrier(Threads, b =>
        {
            if (b.CurrentPhaseNumber % count == 0)
                cache.Clear(); // once more
        });
        await Task.WhenAll(Enumerable.Range(0, Threads).Select(_ => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < count * times; i++)
            {
                all.SignalAndWait(TimeSpan.FromSeconds(30));
                FileCache.Found found;
                KeptFile? file;
                while ((found = cache.FindOrJoin(names[i % count], default, long.MaxValue, mayWait: true, joins: true, out file, out Task<bool>? reading)) == FileCache.Found.Coming)
                {
                    Interlocked.Increment(ref joined);
                    if (!reading!.Result)
                        Interlocked.Increment(ref wrong);
                }

                if (found != FileCache.Found.Contents || file!.Contents.Length != size)
                    Interlocked.Increment(ref wrong);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal((0, count * times, count), (wrong, cache.Misses, cache.Count));
        return joined;
    }

    /// <summary>A file that is not kept is read by each of those who have waited for it: they do not come one after the other for it.</summary>
    [Fact]
    public async Task What_is_not_for_here_is_not_waited_for_twice()
    {
        Assert.SkipUnless(Environment.ProcessorCount > 1, "With one processor, nobody comes while another reads.");
        string path = PathOf("new");
        var cache = new FileCache();
        bool? joinsAgain = null;
        for (int i = 0; i < 400 && joinsAgain != false; i++)
        {
            await File.WriteAllBytesAsync(path, new byte[900_000], TestContext.Current.CancellationToken); // just now: it is not kept, unless that was a tenth of a second ago
            using var both = new Barrier(2);
            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                both.SignalAndWait(TestContext.Current.CancellationToken);
                if (cache.FindOrJoin(FileNames.KeyOf(path), default, long.MaxValue, mayWait: true, joins: true, out KeptFile? _, out Task<bool>? reading) == FileCache.Found.Coming)
                    joinsAgain = await reading!;
            }, TestContext.Current.CancellationToken)));
        }

        Assert.False(joinsAgain);
    }

    /// <summary>A thread that serves others asks without waiting, and nothing of the file is in memory for it.</summary>
    [Fact]
    public async Task What_a_disk_has_to_bring_is_said_to_who_may_not_wait()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only a ring may not wait.");
        string path = Path.Combine("/dev/shm", $"evariops-{Guid.NewGuid():n}"); // of a file system in memory: it does not say what it has, and is taken as a disk is
        try
        {
            foreach (int size in (int[])[1000, 900_000])
            {
                File.WriteAllBytes(path, new byte[size]);
                await SettleAsync();
                byte[] name = FileNames.KeyOf(path);
                var cache = new FileCache();
                Assert.Equal(FileCache.Found.OnDisk, cache.Find(name, default, long.MaxValue, mayWait: false, out _));
                Assert.Equal((0, 0), (cache.Count, cache.Misses));
                Assert.Equal(FileCache.Found.Contents, cache.Find(name, default, long.MaxValue, mayWait: true, out _));
                Assert.Equal(FileCache.Found.Contents, cache.Find(name, default, long.MaxValue, mayWait: false, out _));
                Assert.Equal((1, 1, 1), (cache.Count, cache.Misses, cache.Hits));
                File.Delete(path);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
