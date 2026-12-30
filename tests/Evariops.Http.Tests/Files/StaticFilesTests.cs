using System.Globalization;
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
            .Map(Verb.Get, "/files/private/", static exchange =>
            {
                exchange.Respond(403);
                return default;
            })
            .Map(Verb.Get, "/files/", StaticFiles.Of(files));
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
}
