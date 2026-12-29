using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What the cache gives is what the disk has, whatever happened to the file.</summary>
public sealed class FileCacheTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("evariops-http-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string? Read(FileCache cache, string path) =>
        cache.TryRead(Encoding.UTF8.GetBytes(path), out ReadOnlyMemory<byte> contents) ? Encoding.UTF8.GetString(contents.Span) : null;

    [Fact]
    public async Task A_file_is_kept_then_read_again_once_it_was_replaced()
    {
        string path = Path.Combine(_directory, "a"), other = Path.Combine(_directory, "b");
        File.WriteAllText(path, "before");
        await Task.Delay(250, TestContext.Current.CancellationToken); // left alone for long enough to be kept
        var cache = new FileCache();
        Assert.Equal("before", Read(cache, path));
        Assert.Equal(6, cache.HeldBytes);
        File.WriteAllText(other, "after!");
        File.Move(other, path, overwrite: true);
        Assert.Equal("after!", Read(cache, path));
    }

    [Fact]
    public void What_is_no_file_is_not_given()
    {
        var cache = new FileCache();
        Assert.Null(Read(cache, _directory));
        Assert.Null(Read(cache, Path.Combine(_directory, "none")));
        Assert.Null(Read(cache, ""));
    }
}
