using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What Windows says of a file, whichever file system has it. How that is read is tried on Linux too; what the system really says, there alone.</summary>
public sealed class WindowsFileTests
{
    private const uint Directory = 0x10, Archive = 0x20, Device = 0x40;

    private static FileIdentity Of(WindowsFile.Status status, bool isFile = true)
    {
        Assert.Equal(isFile, WindowsFile.TryRead(in status, out FileIdentity identity));
        return identity;
    }

    [Fact]
    public void NTFS_ReFS_and_FAT_each_tell_their_files_apart()
    {
        const ulong Ntfs = 0x0005_0000_0001_2345;
        Assert.Equal((UInt128)Ntfs, Of(new() { ShortId = Ntfs, Id = Ntfs, Attributes = Archive }).File);
        Assert.Equal(new UInt128(0x701, 0x2A), Of(new() { ShortId = ulong.MaxValue, Id = 0x2A, IdAbove = 0x701, Attributes = Archive }).File); // it has none of 64 bits
        Assert.NotEqual(Of(new() { Id = 0x2A, IdAbove = 0x701 }), Of(new() { Id = 0x2A, IdAbove = 0x702 }));
        Assert.Equal((UInt128)77, Of(new() { ShortId = 77, Attributes = Archive }).File); // and FAT has none of 128
    }

    [Fact]
    public void Anything_that_changes_makes_another()
    {
        var status = new WindowsFile.Status { Id = 1, Volume = 2, Size = 3, Modified = 40_000_000, Changed = 50_000_000 };
        FileIdentity before = Of(status);
        Assert.Equal(before, Of(status));
        Assert.NotEqual(before, Of(status with { Id = 9 }));
        Assert.NotEqual(before, Of(status with { Volume = 9 }));
        Assert.NotEqual(before, Of(status with { Size = 9 }));
        Assert.NotEqual(before, Of(status with { Modified = 40_000_001 }));
        Assert.NotEqual(before, Of(status with { Changed = 50_000_001 }));
        Of(status with { Attributes = Directory }, isFile: false);
        Of(status with { Attributes = Device }, isFile: false);
    }

    [Theory]
    [InlineData(116_444_736_000_000_000, 0, 0)]
    [InlineData(116_444_736_000_000_001, 0, 100)]
    [InlineData(116_444_735_999_999_999, -1, 999_999_900)]
    [InlineData(0, -11_644_473_600, 0)]
    [InlineData(134_000_000_001_234_567, 1_755_526_400, 123_456_700)]
    public void Its_times_are_those_of_everybody(long fileTime, long seconds, uint nanoseconds)
    {
        Assert.Equal((seconds, nanoseconds), WindowsFile.TimeOf(fileTime));
        Assert.Equal(DateTime.FromFileTimeUtc(fileTime), DateTime.UnixEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + nanoseconds / 100));
    }

    /// <summary>FAT does not know when a file changed: it is when its bytes did.</summary>
    [Fact]
    public void One_that_does_not_say_when_it_changed_changed_when_it_was_modified()
    {
        FileIdentity identity = Of(new() { Modified = 134_000_000_001_234_567 });
        Assert.Equal((identity.Modified, identity.ModifiedNanoseconds), (identity.Changed, identity.ChangedNanoseconds));
    }

    /// <summary>On each volume of this machine, NTFS and ReFS among them where it has both: a file is the same by its name and once it is open, or nothing would ever be kept.</summary>
    [Fact]
    public async Task A_file_is_the_same_by_its_name_and_once_it_is_open()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This is of Windows.");
        var formats = new List<string>();
        foreach (DriveInfo drive in DriveInfo.GetDrives().Where(static d => d is { DriveType: DriveType.Fixed, IsReady: true }))
        {
            string directory = Path.Combine(drive.Name == Path.GetPathRoot(Path.GetTempPath()) ? Path.GetTempPath() : drive.Name, $"evariops-{Guid.NewGuid():n}");
            try
            {
                System.IO.Directory.CreateDirectory(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue; // not for whoever runs this
            }

            try
            {
                string path = Path.Combine(directory, "File.txt"), other = Path.Combine(directory, "other"), link = Path.Combine(directory, "link");
                await File.WriteAllTextAsync(path, "content", TestContext.Current.CancellationToken);
                await File.WriteAllTextAsync(other, "content", TestContext.Current.CancellationToken);
                File.CreateSymbolicLink(link, path);
                Assert.True(FileIdentity.TryRead(FileNames.KeyOf(path), out FileIdentity named));
                using (OpenFile file = OpenFile.Open(FileNames.Whole(path)))
                {
                    Assert.True(FileIdentity.TryRead(file.Handle, out FileIdentity opened));
                    Assert.Equal(named, opened);
                    Assert.Equal((7, 7ul), (file.Length, named.Size));
                }

                Assert.True(FileIdentity.TryRead(FileNames.KeyOf(path.ToUpperInvariant()), out FileIdentity shouted));
                Assert.True(FileIdentity.TryRead(FileNames.KeyOf(link), out FileIdentity linked));
                Assert.Equal((named, named), (shouted, linked));
                Assert.True(FileIdentity.TryRead(FileNames.KeyOf(other), out FileIdentity another));
                Assert.NotEqual(named.File, another.File);
                foreach (string none in (string[])[directory, path + ".", path + " ", path + "::$DATA/", Path.Combine(directory, "none"), Path.Combine(directory, "none", "none")])
                    Assert.False(FileIdentity.TryRead(Encoding.UTF8.GetBytes(FileNames.AsItIs(none)), out _), none);

                // Many ways to ask for one file, and it is kept once
                var cache = new FileCache();
                await Task.Delay(250, TestContext.Current.CancellationToken);
                foreach (string name in (string[])[path, path.ToUpperInvariant(), path.ToLowerInvariant()])
                    Assert.Equal(FileCache.Found.Contents, cache.Find(FileNames.KeyOf(name), default, long.MaxValue, mayWait: true, out _));
                Assert.Equal((1, 1, 2), (cache.Count, cache.Misses, cache.Hits));
                Assert.True(cache.Remove(path.ToUpperInvariant()));
                formats.Add(drive.DriveFormat);
            }
            finally
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }

        TestContext.Current.TestOutputHelper!.WriteLine(string.Join(", ", formats));
        Assert.Contains("NTFS", formats);
    }
}
