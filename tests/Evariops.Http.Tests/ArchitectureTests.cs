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
            Assert.True((a.Name!.StartsWith("System.", StringComparison.Ordinal) && a.Name != "System.Net.Quic") || a.Name is "Evariops.IO.Rings" or "Evariops.IO.Rings.Transport" or "Evariops.Formats.SimdJson" or "Microsoft.Extensions.Logging.Abstractions" or "ManagedCompressions.Brotli" or "ManagedCompressions.Zlib" or "Microsoft.Win32.Primitives", a.Name));

    /// <summary>None but the system's own. .NET calls another itself: OpenSSL, for its cryptography.</summary>
    [Fact]
    public void It_calls_no_native_library_but_that_of_the_system()
    {
        using var file = new PEReader(File.OpenRead(s_engine.Location));
        MetadataReader metadata = file.GetMetadataReader();
        Assert.Equal(["libc"],
            Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.ModuleRef))
                .Select(row => metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name)).Order(StringComparer.Ordinal));
    }

    /// <summary>QUIC is beside the server, which does without it: it is .NET, that server and its rings, and nothing native.</summary>
    [Fact]
    public void QUIC_needs_the_server_and_not_the_other_way_round()
    {
        Assembly quic = typeof(Evariops.Http.Quic.PacketKeys).Assembly;
        Assert.All(quic.GetReferencedAssemblies(), static a => Assert.True((a.Name!.StartsWith("System.", StringComparison.Ordinal) && a.Name != "System.Net.Quic") || a.Name is "Evariops.Http" or "Evariops.IO.Rings.Transport", a.Name));
        Assert.DoesNotContain(s_engine.GetReferencedAssemblies(), a => a.Name == quic.GetName().Name);
        using var file = new PEReader(File.OpenRead(quic.Location));
        Assert.Equal(0, file.GetMetadataReader().GetTableRowCount(TableIndex.ModuleRef));
    }

    /// <summary>What is of the wire is nobody's to use: only these namespaces are public.</summary>
    [Fact]
    public void Only_these_namespaces_are_public() =>
        Assert.Equal(["Evariops.Http", "Evariops.Http.Files", "Evariops.Http.Hosting", "Evariops.Http.Tls", "Evariops.Http.WebSockets"],
            s_engine.GetExportedTypes().Select(static t => t.Namespace).Distinct().Order(StringComparer.Ordinal));
}
