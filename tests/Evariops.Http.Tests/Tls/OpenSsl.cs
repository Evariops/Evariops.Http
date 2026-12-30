using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Evariops.Http.Tests.Tls;

/// <summary>The OpenSSL that the clients of the tests are made of. Linux has it. On Windows it is the one that its installer puts under Program Files, or that the path leads to.</summary>
internal static class OpenSsl
{
    public const string Ssl = "libssl.so.3", Crypto = "libcrypto.so.3";

    [ModuleInitializer]
    internal static void Begin()
    {
        if (OperatingSystem.IsWindows())
            NativeLibrary.SetDllImportResolver(typeof(OpenSsl).Assembly, static (name, _, _) => name is Ssl or Crypto ? Find(name) : 0);
    }

    private static nint Find(string name)
    {
        string file = $"{name[..name.IndexOf('.', StringComparison.Ordinal)]}-3-{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64")}.dll";
        string[] places = [.. Directories().Select(directory => Path.Combine(directory, file))];
        foreach (string place in places)
        {
            if (File.Exists(place) && NativeLibrary.TryLoad(place, out nint library))
                return library;
        }

        throw new DllNotFoundException($"The clients of these tests are made of OpenSSL 3.5 or later. Looked for: {string.Join(", ", places)}");
    }

    private static IEnumerable<string> Directories()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return [.. from product in (string[])["OpenSSL", "OpenSSL-Win64", "OpenSSL-Win64-ARM"] select Path.Combine(programs, product, "bin"),
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)];
    }
}
