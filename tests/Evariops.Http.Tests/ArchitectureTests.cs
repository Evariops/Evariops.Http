using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Evariops.Http.Tests;

/// <summary>What the structure of the repository promises, held by a test rather than by a habit.</summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly s_engine = typeof(Exchange).Assembly;

    /// <summary>No web framework and no container of dependencies: .NET itself, but for its QUIC, which is a native library; io_uring, JSON, and the codecs of the responses.</summary>
    [Fact]
    public void The_server_needs_nothing_but_dotNET_its_rings_its_JSON_and_its_codecs() =>
        Assert.All(s_engine.GetReferencedAssemblies(), static a =>
            Assert.True((a.Name!.StartsWith("System.", StringComparison.Ordinal) && a.Name != "System.Net.Quic") || a.Name is "Evariops.IO.Rings" or "Evariops.IO.Rings.Network" or "Evariops.Formats.SimdJson" or "Microsoft.Extensions.Logging.Abstractions" or "ManagedCompressions.Brotli" or "ManagedCompressions.Zlib" or "ManagedCompressions.Zstd" or "Microsoft.Win32.Primitives", a.Name));

    /// <summary>None but the systems' own: that of Linux, and those of Windows. .NET calls another itself on Linux: OpenSSL, for its cryptography.</summary>
    [Fact]
    public void It_calls_no_native_library_but_that_of_the_system()
    {
        Assert.Equal(["api-ms-win-core-file-l2-1-4.dll", "kernel32.dll", "libc"], NativeLibrariesOf(s_engine));
    }

    private static string[] NativeLibrariesOf(Assembly assembly)
    {
        using var file = new PEReader(File.OpenRead(assembly.Location));
        MetadataReader metadata = file.GetMetadataReader();
        return [..             Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.ModuleRef))
                .Select(row => metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name)).Order(StringComparer.Ordinal)];
    }

    /// <summary>QUIC is beside the server, which does without it: it is .NET, that server and its rings, and nothing native.</summary>
    [Fact]
    public void QUIC_needs_the_server_and_not_the_other_way_round()
    {
        Assembly quic = typeof(Evariops.Http.Quic.PacketKeys).Assembly;
        Assert.All(quic.GetReferencedAssemblies(), static a => Assert.True((a.Name!.StartsWith("System.", StringComparison.Ordinal) && a.Name != "System.Net.Quic") || a.Name is "Evariops.Http" or "Evariops.IO.Rings" or "Evariops.IO.Rings.Network", a.Name));
        Assert.DoesNotContain(s_engine.GetReferencedAssemblies(), a => a.Name == quic.GetName().Name);
        Assert.Empty(NativeLibrariesOf(quic));
    }

    /// <summary>AWS-LC is beside the server too: who does not take that library has no native one but the system's.</summary>
    [Fact]
    public void AWS_LC_needs_the_server_and_not_the_other_way_round()
    {
        Assembly awsLc = typeof(Evariops.Http.Tls.AwsLcCryptography).Assembly;
        Assert.All(awsLc.GetReferencedAssemblies(), static a => Assert.True(a.Name!.StartsWith("System.", StringComparison.Ordinal) || a.Name is "Evariops.Http" or "Microsoft.Win32.Primitives", a.Name));
        Assert.DoesNotContain(s_engine.GetReferencedAssemblies(), a => a.Name == awsLc.GetName().Name);
        Assert.Equal(["awslc"], NativeLibrariesOf(awsLc));
    }

    /// <summary>
    /// Nothing is of a thread. A request goes from one to another whenever it waits, and two of them have the same one in turn: what is kept there is of both, as the message of one WebSocket was that of another. What
    /// serves again is taken by one at a time (<c>Spare</c>).
    /// </summary>
    [Fact]
    public void Nothing_is_kept_by_thread()
    {
        const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (Assembly assembly in (Assembly[])[s_engine, typeof(Evariops.Http.Quic.PacketKeys).Assembly, typeof(Evariops.Http.Tls.AwsLcCryptography).Assembly])
        {
            Assert.Empty(assembly.GetTypes().SelectMany(static t => t.GetFields(All)).Where(static f => f.IsDefined(typeof(ThreadStaticAttribute))
                || (f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() is var of && (of == typeof(ThreadLocal<>) || of == typeof(AsyncLocal<>)))).Select(static f => $"{f.DeclaringType}.{f.Name}"));
        }
    }

    /// <summary>What is of the wire is nobody's to use: only these namespaces are public.</summary>
    [Fact]
    public void Only_these_namespaces_are_public() =>
        Assert.Equal(["Evariops.Http", "Evariops.Http.Files", "Evariops.Http.Hosting", "Evariops.Http.Tls", "Evariops.Http.WebSockets"],
            s_engine.GetExportedTypes().Select(static t => t.Namespace).Distinct().Order(StringComparer.Ordinal));
}
