using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// The vectors of Wycheproof (https://github.com/C2SP/wycheproof): what is right, what is wrong, and what other libraries were wrong about. They are not in this repository. The first test that asks for them
/// fetches them as Go does for its own: a version of a module that nobody can change any more, by the checksum that https://sum.golang.org tells everybody. They are kept in <c>artifacts/wycheproof</c>, and
/// looked at again each time.
/// </summary>
internal static class Wycheproof
{
    private const string Module = "github.com/C2SP/wycheproof", Version = "v0.0.0-20261214140904-cb2308fa39a7", Checksum = "h1:FMZZQa/3zoXRLiTsyqcIdaKBPpuhhjypvQIeExPk9VE=";

    private static readonly string s_file = Path.Combine(typeof(Wycheproof).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static a => a.Key == "Vectors").Value!, Version + ".zip");

    private static readonly Lazy<Task<byte[]>> s_all = new(ReadAsync);

    /// <summary>One case.</summary>
    /// <param name="group">What it has in common with others.</param>
    /// <param name="test">What it has of its own.</param>
    public readonly struct Case(JsonElement group, JsonElement test)
    {
        public int Id => test.GetProperty("tcId").GetInt32();

        public bool IsValid => test.GetProperty("result").GetString() == "valid";

        public byte[] this[string name] => Convert.FromHexString(test.GetProperty(name).GetString()!);

        public int Number(string name) => test.GetProperty(name).GetInt32();

        public int OfGroup(string name) => group.GetProperty(name).GetInt32();

        public bool Has(string flag) => test.GetProperty("flags").EnumerateArray().Any(f => f.GetString() == flag);
    }

    /// <summary>Tries all the cases of a file, and says which ones are not as they should be. There have to be as many as are known, or somebody would think that they were tried.</summary>
    public static async Task TryAllAsync(string file, int count, Func<Case, bool> isRight)
    {
        byte[] zip = [];
        try
        {
            zip = await s_all.Value.WaitAsync(TestContext.Current.CancellationToken);
        }
        catch (HttpRequestException e) when (Environment.GetEnvironmentVariable("CI") != "true")
        {
            Assert.Skip($"The vectors are not here, and cannot be fetched: {e.Message}");
        }

        using var files = new ZipArchive(new MemoryStream(zip));
        await using Stream content = files.GetEntry($"{Module}@{Version}/testvectors_v1/{file}_test.json")!.Open();
        using JsonDocument all = await JsonDocument.ParseAsync(content, cancellationToken: TestContext.Current.CancellationToken);
        Case[] cases = [.. from g in all.RootElement.GetProperty("testGroups").EnumerateArray() from t in g.GetProperty("tests").EnumerateArray() select new Case(g, t)];
        var wrong = new List<string>();
        foreach (Case one in cases)
        {
            try
            {
                if (!isRight(one))
                    wrong.Add(one.Id.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception e)
            {
                wrong.Add($"{one.Id} ({e.GetType().Name}: {e.Message})");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cases.Length} in {file}: {string.Join(", ", wrong.Take(20))}");
        Assert.Equal(count, cases.Length);
    }

    private static async Task<byte[]> ReadAsync()
    {
        try
        {
            byte[] kept = await File.ReadAllBytesAsync(s_file);
            if (await ChecksumOfAsync(kept) == Checksum)
                return kept;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            // It is not there, or is not what it was
        }

        using var client = new HttpClient();
        string module = string.Concat(Module.Select(static c => char.IsAsciiLetterUpper(c) ? "!" + char.ToLowerInvariant(c) : c.ToString())); // for places where A and a are the same
        byte[] zip = await client.GetByteArrayAsync($"https://proxy.golang.org/{module}/@v/{Version}.zip");
        if (await ChecksumOfAsync(zip) is var checksum && checksum != Checksum)
            throw new CryptographicException($"The vectors that came are not those that were asked for: {checksum}.");

        // Another process may be at it too: none sees a half of it, and all have the same
        Directory.CreateDirectory(Path.GetDirectoryName(s_file)!);
        string aside = $"{s_file}.{Guid.NewGuid():n}";
        await File.WriteAllBytesAsync(aside, zip);
        File.Move(aside, s_file, overwrite: true);
        return zip;
    }

    /// <summary>What Go signs (golang.org/x/mod/sumdb/dirhash): the hash of the hashes of all files, by their names.</summary>
    private static async Task<string> ChecksumOfAsync(byte[] zip)
    {
        using var files = new ZipArchive(new MemoryStream(zip));
        var lines = new StringBuilder();
        foreach (ZipArchiveEntry file in files.Entries.Where(static e => !e.FullName.EndsWith('/')).OrderBy(static e => e.FullName, StringComparer.Ordinal))
        {
            await using Stream content = file.Open();
            lines.Append(CultureInfo.InvariantCulture, $"{Convert.ToHexStringLower(await SHA256.HashDataAsync(content))}  {file.FullName}\n");
        }

        return "h1:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(lines.ToString())));
    }
}
