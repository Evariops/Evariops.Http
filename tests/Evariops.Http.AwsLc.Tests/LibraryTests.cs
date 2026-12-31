using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Evariops.Http.AwsLc;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>The library itself: it has all that is called of it, and a server does not start without it, nor with another.</summary>
public sealed class LibraryTests
{
    private const string Told = "EVARIOPS_AWS_LC_IS"; // to the process that has another library

    /// <summary>One that lacks a function is found out when that is called, which for some is once a client errs.</summary>
    [Fact]
    public void It_has_every_function_that_is_called()
    {
        _ = UnderTest.AwsLc;
        Assert.SkipUnless(RuntimeFeature.IsDynamicCodeSupported, "A native program does not know what it calls by its name.");
        const BindingFlags All = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        IEnumerable<MethodInfo> methods = [.. typeof(Native).GetMethods(All), .. typeof(Native).GetNestedType("Unclean", BindingFlags.NonPublic)!.GetMethods(All)];
        string[] names = [.. methods.Select(static m => m.GetCustomAttribute<DllImportAttribute>()?.EntryPoint).OfType<string>().Distinct()];
        Assert.InRange(names.Length, 35, 60);
        nint library = NativeLibrary.Load(Native.Library, typeof(Native).Assembly, null);
        Assert.All(names, name => Assert.True(NativeLibrary.TryGetExport(library, name, out _), name));
    }

    /// <summary>In a process of its own, whose directory is this one but for the library: it is looked for once, and is there for good.</summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("no library")]
    [InlineData("another version")]
    public async Task A_server_says_what_is_wrong_with_it_and_does_not_start(string what)
    {
        _ = UnderTest.AwsLc;
        string file = OperatingSystem.IsWindows() ? "awslc.dll" : "libawslc.so", directory = Directory.CreateTempSubdirectory("evariops-aws-lc-").FullName, program = Path.Combine(directory, RuntimeFeature.IsDynamicCodeSupported ? typeof(LibraryTests).Assembly.GetName().Name + ".dll" : Path.GetFileName(Environment.ProcessPath!));
        try
        {
            foreach (string one in Directory.EnumerateFiles(AppContext.BaseDirectory))
                File.Copy(one, Path.Combine(directory, Path.GetFileName(one)));
            byte[] library = await File.ReadAllBytesAsync(Path.Combine(directory, file), TestContext.Current.CancellationToken), version = Encoding.ASCII.GetBytes(AwsLcCryptography.Version!);
            File.Delete(Path.Combine(directory, file));
            if (what == "no library")
                library = "What a proxy says that lets nobody download it"u8.ToArray();
            for (int at; what == "another version" && (at = library.AsSpan().IndexOf(version)) >= 0;)
                library[at + version.Length - 1] ^= 1; // the last of its numbers
            if (what != "missing")
                await File.WriteAllBytesAsync(Path.Combine(directory, file), library, TestContext.Current.CancellationToken);

            string dotnet = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            string[] asked = ["-method", $"{typeof(LibraryTests).FullName}.{nameof(It_is_not_the_one_that_is_wanted)}"];
            ProcessStartInfo start = RuntimeFeature.IsDynamicCodeSupported ? new(Path.GetFullPath(dotnet), [program, .. asked]) : new(program, asked);
            start.RedirectStandardOutput = true;
            start.Environment[Told] = what;
            start.Environment.Remove("EVARIOPS_CRYPTOGRAPHY");
            using Process process = Process.Start(start)!;
            string said = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0 && said.Contains("Total: 1, Errors: 0, Failed: 0, Skipped: 0", StringComparison.Ordinal), said);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task It_is_not_the_one_that_is_wanted()
    {
        string? what = Environment.GetEnvironmentVariable(Told);
        Assert.SkipWhen(what is null, "This is for the process that another test starts.");
        Assert.False(AwsLcCryptography.IsSupported);
        Assert.Equal(what == "another version", AwsLcCryptography.Version is not null);
        using var identity = new TestIdentity();
        await using HttpServer server = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0", "https://127.0.0.1:0").UseCertificate(identity.Server).UseAwsLc().Build();
        string why = Assert.Throws<PlatformNotSupportedException>(server.Start).Message;
        Assert.Contains(what == "another version" ? $"is {AwsLcCryptography.Version}, and this is for AWS-LC " : "AWS-LC is not there for this system", why, StringComparison.Ordinal);
        Assert.Empty(server.Addresses); // it does not listen in clear either
    }
}
