using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>A file is found by its path as long as it is the one that was read, while others come and go.</summary>
public sealed class FileTableTests
{
    /// <summary>Few hashes for many files, when it is told so: they have to be told from each other all the same.</summary>
    private static KeptFile FileOf(int n, int hashes = int.MaxValue) =>
        new(Encoding.ASCII.GetBytes($"/{n}"), n % hashes * 31, new FileIdentity((ulong)n + 1, 0, 0, 0, 0, 0, 0, 0), []);

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(7)]
    [InlineData(1)]
    public void What_was_added_is_there_until_it_is_removed(int hashes)
    {
        const int Count = 2000;
        var random = new Random(1);
        var table = new FileTable();
        KeptFile[] files = [.. Enumerable.Range(0, Count).Select(n => FileOf(n, hashes))];
        var isThere = new bool[Count];
        for (int step = 0; step < 10_000; step++)
        {
            int n = random.Next(Count);
            Assert.Same(isThere[n] ? files[n] : null, table.Find(files[n].Hash, files[n].Identity));
            Assert.Same(isThere[n] ? files[n] : null, table.Find(files[n].Hash, files[n].Path));
            Assert.Null(table.Find(files[n].Hash, files[n].Identity with { Size = 1 })); // written to since
            if (isThere[n])
                table.Remove(files[n]);
            else
                table.Add(files[n]);
            isThere[n] = !isThere[n];
            Assert.Equal(isThere.Count(static i => i), table.Count);
        }
    }

    [Fact]
    public async Task Who_reads_while_it_grows_gets_the_right_one_or_none()
    {
        const int Always = 100;
        for (int round = 0; round < 20; round++)
        {
            var table = new FileTable();
            KeptFile[] files = [.. Enumerable.Range(0, 20_000).Select(static n => FileOf(n, 5000))];
            foreach (KeptFile file in files[..Always])
                table.Add(file);
            bool isOver = false;
            Task<int>[] readers = [.. Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                int missed = 0;
                for (int n = 0; !Volatile.Read(ref isOver); n = (n + 1) % Always)
                {
                    KeptFile? found = table.Find(files[n].Hash, files[n].Identity);
                    if (found is null)
                        missed++;
                    else if (found != files[n])
                        Assert.Fail($"{n}");
                }

                return missed;
            }, TestContext.Current.CancellationToken))];
            foreach (KeptFile file in files[Always..])
                table.Add(file);
            for (int n = Always; n < files.Length; n += 2)
                table.Remove(files[n]);
            Volatile.Write(ref isOver, true);
            await Task.WhenAll(readers);
            foreach (KeptFile file in files[..Always])
                Assert.Same(file, table.Find(file.Hash, file.Identity)); // once it has grown, all are there
        }
    }
}
