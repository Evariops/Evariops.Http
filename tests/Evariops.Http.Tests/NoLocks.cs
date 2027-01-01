using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Evariops.Http.Tests;

/// <summary>Finds where a library has a lock, or waits for another thread. It sees all that goes by .NET, and not what somebody would write by himself as a loop.</summary>
internal static class NoLocks
{
    private static readonly string[] s_types =
    [
        "System.Threading.Monitor", "System.Threading.Lock", "System.Threading.SpinLock", "System.Threading.SpinWait", "System.Threading.SemaphoreSlim", "System.Threading.Semaphore", "System.Threading.Mutex",
        "System.Threading.ManualResetEvent", "System.Threading.ManualResetEventSlim", "System.Threading.AutoResetEvent", "System.Threading.ReaderWriterLockSlim", "System.Threading.Barrier", "System.Threading.CountdownEvent",
        "System.Threading.LazyInitializer", "System.Lazy`1", "System.Runtime.CompilerServices.ConditionalWeakTable`2",
    ];

    private static readonly string[] s_members =
    [
        "System.Threading.Thread.Yield", "System.Threading.Thread.Sleep", "System.Threading.Thread.Join", "System.Threading.Thread.SpinWait", "System.Threading.Tasks.Task.Wait", "System.Threading.Tasks.Task.WaitAll",
        "System.Threading.Tasks.Task.WaitAny", "System.Threading.Tasks.Task`1.get_Result", "System.Buffers.ArrayPool`1.get_Shared",
    ];

    /// <summary>The types of <paramref name="library"/> that do, each by its name and by what it uses.</summary>
    public static string[] In(Assembly library)
    {
        using var file = new PEReader(File.OpenRead(library.Location));
        MetadataReader metadata = file.GetMetadataReader();
        var uses = new Dictionary<int, string>();
        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference member = metadata.GetMemberReference(handle);
            string type = member.Parent.Kind switch
            {
                HandleKind.TypeReference => NameOf(metadata, (TypeReferenceHandle)member.Parent),
                HandleKind.TypeSpecification => NameOf(metadata, (TypeSpecificationHandle)member.Parent),
                _ => "",
            };
            if (s_types.Contains(type) || type.StartsWith("System.Collections.Concurrent.", StringComparison.Ordinal) || type.StartsWith("System.Threading.Channels.", StringComparison.Ordinal) || s_members.Contains($"{type}.{metadata.GetString(member.Name)}"))
                uses.Add(MetadataTokens.GetToken(handle), type.Split('.')[^1].Split('`')[0]);
        }

        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (MethodDefinitionHandle handle in metadata.MethodDefinitions)
        {
            MethodDefinition method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            ReadOnlySpan<byte> code = file.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
            for (int i = 0; i + 4 < code.Length; i++)
            {
                const byte Call = 0x28, CallVirtual = 0x6F, New = 0x73;
                if (code[i] is Call or CallVirtual or New && uses.TryGetValue(BitConverter.ToInt32(code[(i + 1)..]), out string? what))
                    found.Add($"{Outermost(metadata, method.GetDeclaringType())}: {what}");
            }
        }

        return [.. found];
    }

    private static string Outermost(MetadataReader metadata, TypeDefinitionHandle type)
    {
        while (metadata.GetTypeDefinition(type).GetDeclaringType() is { IsNil: false } around)
            type = around;
        return metadata.GetString(metadata.GetTypeDefinition(type).Name);
    }

    private static string NameOf(MetadataReader metadata, TypeReferenceHandle handle)
    {
        TypeReference type = metadata.GetTypeReference(handle);
        return type.ResolutionScope.Kind == HandleKind.TypeReference ? NameOf(metadata, (TypeReferenceHandle)type.ResolutionScope) // what is nested there is of it
            : $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}";
    }

    private static string NameOf(MetadataReader metadata, TypeSpecificationHandle handle)
    {
        BlobReader blob = metadata.GetBlobReader(metadata.GetTypeSpecification(handle).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
            return "";
        blob.ReadSignatureTypeCode(); // a class, or a structure
        EntityHandle type = blob.ReadTypeHandle();
        return type.Kind == HandleKind.TypeReference ? NameOf(metadata, (TypeReferenceHandle)type) : "";
    }
}
