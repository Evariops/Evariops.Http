using System.Reflection;

namespace Evariops.Http.Tests;

/// <summary>What the structure of the repository promises, held by a test rather than by a habit.</summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly s_engine = typeof(Exchange).Assembly;

    [Fact]
    public void The_engine_knows_neither_ASPNET_Core_nor_a_transport() =>
        Assert.DoesNotContain(s_engine.GetReferencedAssemblies(), static a =>
            a.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
            || a.Name.StartsWith("Microsoft.Extensions", StringComparison.Ordinal)
            || a.Name.StartsWith("Evariops.IO", StringComparison.Ordinal));

    /// <summary>What is of the wire is nobody's to use: only these namespaces are public.</summary>
    [Fact]
    public void Only_these_namespaces_are_public() =>
        Assert.Equal(["Evariops.Http", "Evariops.Http.Files", "Evariops.Http.Hosting", "Evariops.Http.Tls", "Evariops.Http.WebSockets"],
            s_engine.GetExportedTypes().Select(static t => t.Namespace).Distinct().Order(StringComparer.Ordinal));
}
