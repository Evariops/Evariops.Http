using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Evariops.Http.Tests;

/// <summary>What the structure of the repository promises, held by a test rather than by a habit.</summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly s_engine = typeof(Exchange).Assembly;

    /// <summary>No web framework and no container of dependencies: .NET itself, io_uring, and the codecs of the responses.</summary>
    [Fact]
    public void The_server_needs_nothing_but_dotNET_its_rings_and_its_codecs() =>
        Assert.All(s_engine.GetReferencedAssemblies(), static a =>
            Assert.True(a.Name!.StartsWith("System.", StringComparison.Ordinal) || a.Name is "Evariops.IO.Rings" or "Evariops.IO.Rings.Transport" or "ManagedCompressions.Brotli" or "ManagedCompressions.Zlib" or "Microsoft.Win32.Primitives", a.Name));

    /// <summary>The goal is none but the system's own: one that leaves is taken out of here, and none is added. .NET calls libmsquic itself.</summary>
    [Fact]
    public void The_native_libraries_it_calls_only_get_fewer()
    {
        using var file = new PEReader(File.OpenRead(s_engine.Location));
        MetadataReader metadata = file.GetMetadataReader();
        Assert.Equal(["libc", "libcrypto.so.3", "libssl.so.3"],
            Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.ModuleRef))
                .Select(row => metadata.GetString(metadata.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name)).Order(StringComparer.Ordinal));
    }

    /// <summary>What is of the wire is nobody's to use: only these namespaces are public.</summary>
    [Fact]
    public void Only_these_namespaces_are_public() =>
        Assert.Equal(["Evariops.Http", "Evariops.Http.Files", "Evariops.Http.Hosting", "Evariops.Http.Tls", "Evariops.Http.WebSockets"],
            s_engine.GetExportedTypes().Select(static t => t.Namespace).Distinct().Order(StringComparer.Ordinal));
}
