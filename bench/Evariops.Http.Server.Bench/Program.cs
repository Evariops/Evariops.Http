using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Server.Bench;
using Chosen = Evariops.Http.Chosen;

// What a request costs the server, by whose cryptography it has:
//   dotnet run --project bench/Evariops.Http.Server.Bench -c Release -- [what the names of the rows hold]
// One server for each, on a core that nothing else is put on, and one client at a time, on others.
if (args is ["serve", var identities])
    return await Serving.RunAsync(identities);
if (args is ["load", var what, .. var servers])
    return Load.Run(what, servers);
if (!Evariops.Http.AwsLc.AwsLc.IsThere)
{
    Console.Error.WriteLine("AWS-LC is not there. To make it, with git, CMake and a C compiler:\n  dotnet build bench/Evariops.Http.AwsLc -t:BuildAwsLc");
    return 1;
}

string directory = Directory.CreateTempSubdirectory("evariops-bench-").FullName;
List<Process> running = [];
try
{
    Files.Write(directory);
    List<string> told = [];
    foreach (string name in (string[])[Load.NoTls, Chosen.DotNet, Chosen.OpenSsl, Chosen.AwsLc])
    {
        // Each has a process: .NET compiles by what one does, and one that does two things does neither as well
        Process server = Start([Cores.Server], ["serve", directory], (Chosen.Variable, name == Load.NoTls ? Chosen.DotNet : name), ("DOTNET_PROCESSOR_COUNT", "1"));
        running.Add(server);
        string ports = await server.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException($"The server with {name} does not start.");
        told.Add($"{name},{server.Id},{ports}");
    }

    Console.WriteLine($".NET {Environment.Version}; {Evariops.Http.AwsLc.AwsLc.Version}; the server on CPU {Cores.Server}, the client on {Cores.Client.Length} others.\n");
    Console.WriteLine("Microseconds that each keeps the core of the server busy, and how many it answers in a second. A question mark: it was not the same twice.\n");
    Console.WriteLine($"| {"",-44} | {"no TLS",18} | {".NET",18} | {"OpenSSL, directly",18} | {"AWS-LC",18} |");
    Console.WriteLine($"|:{new string('-', 44)}-|{string.Concat(Enumerable.Repeat("-------------------:|", 4))}");
    foreach (Scenario scenario in Scenario.All.Where(s => args.Length == 0 || s.Title.Contains(args[0], StringComparison.OrdinalIgnoreCase)))
    {
        // The strict profile has a group that OpenSSL offers nobody unless it is told
        using Process client = Start(Cores.Client, ["load", scenario.Name, .. told], ("OPENSSL_CONF", Path.Combine(directory, scenario.IsStrict ? "strict.cnf" : "web.cnf")), ("SERVER_CERTIFICATE", Path.Combine(directory, "web.crt")));
        string[] lines = (await client.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await client.WaitForExitAsync();
        if (client.ExitCode != 0)
            throw new InvalidOperationException($"The client fails: {scenario.Title}.");
        Dictionary<string, string> cells = lines.Select(static l => l.Split('\t')).ToDictionary(static l => l[0], static l =>
            $"{double.Parse(l[1], CultureInfo.InvariantCulture).ToString("N1", CultureInfo.InvariantCulture)} ({double.Parse(l[2], CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture)}){l[3]}");
        string Cell(string name) => cells.GetValueOrDefault(name, "–");
        Console.WriteLine($"| {scenario.Title,-44} | {Cell(Load.NoTls),18} | {Cell(Chosen.DotNet),18} | {Cell(Chosen.OpenSsl),18} | {Cell(Chosen.AwsLc),18} |");
    }

    return 0;
}
finally
{
    foreach (Process server in running)
    {
        server.StandardInput.Close(); // which ends it
        if (!server.WaitForExit(5000))
            server.Kill();
        server.Dispose();
    }

    Directory.Delete(directory, recursive: true);
}

static Process Start(int[] cpus, string[] arguments, params (string Name, string Value)[] environment)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardInput = true };
    if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet")
        start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    start.Environment["DOTNET_GCHeapHardLimit"] = "40000000"; // 1 GB: a bench is not to take the machine from who works on it
    foreach ((string name, string value) in environment)
        start.Environment[name] = value;
    return Cores.StartOn(cpus, start);
}

/// <summary>What is asked, over and over.</summary>
internal sealed record Scenario(string Name, string Title, int Clients, bool IsStrict = false)
{
    public static Scenario[] All { get; } =
    [
        new("small", "A small response, over a kept connection", 64),
        new("large", "64 KiB, over a kept connection", 32),
        new("connect", "A connection and a small response, web", 64),
        new("resume", "The same, with a session of before", 64),
        new("strict", "A connection and a small response, strict", 64, IsStrict: true),
        new("http3", "1 MiB over HTTP/3", 8),
    ];
}

/// <summary>The certificates of the servers, and what the client's OpenSSL is told.</summary>
internal static class Files
{
    public static void Write(string directory)
    {
        using ECDsa point = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Write(directory, "web", new CertificateRequest("CN=localhost", point, HashAlgorithmName.SHA384), point.ExportPkcs8PrivateKeyPem());
#pragma warning disable SYSLIB5006 // to make certificates of ML-DSA is still experimental, to use them is not
        using MLDsa lattice = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
        Write(directory, "strict", new CertificateRequest(new X500DistinguishedName("CN=localhost"), lattice), lattice.ExportPkcs8PrivateKeyPem());
#pragma warning restore SYSLIB5006
        WriteGroups(directory, "web", "X25519MLKEM768");
        WriteGroups(directory, "strict", "MLKEM1024");
    }

    private static void Write(string directory, string name, CertificateRequest request, string key)
    {
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllText(Path.Combine(directory, name + ".crt"), certificate.ExportCertificatePem());
        File.WriteAllText(Path.Combine(directory, name + ".key"), key);
    }

    private static void WriteGroups(string directory, string name, string groups) =>
        File.WriteAllText(Path.Combine(directory, name + ".cnf"), $"openssl_conf = all\n[all]\nssl_conf = ssl\n[ssl]\nsystem_default = tls\n[tls]\nGroups = {groups}\n");
}

/// <summary>Which processors are whose. One is enough for the server, and it has to be the server that is slow: with more, clients on
/// the same machine do not keep it busy. The other thread of its core is left alone, for it would slow it down.</summary>
internal static partial class Cores
{
    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int sched_setaffinity(int thread, nint size, ulong* mask);

    private static readonly int[][] s_all = [.. Directory.GetDirectories("/sys/devices/system/cpu", "cpu*").Select(static d => Path.GetFileName(d)[3..]).Where(static n => int.TryParse(n, out _)).Select(int.Parse).Order()
        .GroupBy(static cpu => File.ReadAllText($"/sys/devices/system/cpu/cpu{cpu}/topology/thread_siblings_list")).Select(static core => core.ToArray())];

    private static int Half => s_all.Length >= 4 ? s_all.Length / 2 : throw new NotSupportedException("It takes four cores at least.");

    public static int Server => s_all[1][0];

    public static int[] Client => [.. s_all.Skip(Half).SelectMany(static core => core)];

    /// <summary>Two cores for each server that is not measured yet, as far as there are.</summary>
    public static int[] ToWarm(int server) => [s_all[2 * server % Half][0], s_all[((2 * server) + 1) % Half][0]];

    /// <summary>All that a process does, now and later.</summary>
    public static void Move(int process, int[] cpus)
    {
        foreach (string thread in Directory.GetDirectories($"/proc/{process}/task"))
            Set(int.Parse(Path.GetFileName(thread)), cpus);
    }

    /// <summary>A process begins where the thread that starts it may run.</summary>
    public static Process StartOn(int[] cpus, ProcessStartInfo start)
    {
        Set(0, cpus);
        try
        {
            return Process.Start(start)!;
        }
        finally
        {
            Set(0, [.. s_all.SelectMany(static core => core)]);
        }
    }

    private static unsafe void Set(int thread, int[] cpus)
    {
        const int NoSuchProcess = 3;
        ulong* mask = stackalloc ulong[16];
        new Span<ulong>(mask, 16).Clear();
        foreach (int cpu in cpus)
            mask[cpu / 64] |= 1UL << (cpu % 64);
        if (sched_setaffinity(thread, 16 * sizeof(ulong), mask) != 0 && Marshal.GetLastPInvokeError() != NoSuchProcess) // a thread may have ended meanwhile
            throw new InvalidOperationException($"The processors cannot be shared out: {Marshal.GetLastPInvokeErrorMessage()}.");
    }
}
