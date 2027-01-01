using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using Evariops.Http.Protocol;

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

    /// <summary>
    /// The server's own code that goes on with a stream object after it has waited, by what holds that it goes on with the same request. All of it is one of these, or it has a <see cref="Claim"/>. To add to these is to have
    /// shown why the object cannot be of another request by then.
    /// </summary>
    private static readonly string[] s_goOnWithTheSame =
    [
        // A read of the body, by what each is made of. The object serves no other when its handler is done before the read (StreamExchange.EndTurn)
        "ExchangeCore.LendNextAsync", "ExchangeCore.LendWholeAsync", "Http2Stream.ReadAsync", "Http2Stream.ReadWhole",
        "Http3Stream.BlockAsync", "Http3Stream.NextFrameAsync", "Http3Stream.NextPieceAsync", "Http3Stream.PullAsync", "Http3Stream.ReadHereAsync", "Http3Stream.ReadOutAsync",
        "Http3Stream.DrainAsync", // the end of the request itself, which is not over before

        // A connection of HTTP/1.1, which begins no request before the one before is over, and nobody reads nor writes any more (Http1Connection.GiveReadUp)
        "ExchangeCore.ReadOverAsync", "Http1Connection.DropBody", "Http1Connection.End", "Http1Connection.Fill", "Http1Connection.FlushBehind", "Http1Connection.FlushOrThrow", "Http1Connection.FlushSlowly", "Http1Connection.GiveReadUp",
        "Http1Connection.ReadMore", "Http1Connection.ReadSlowly", "Http1Connection.ReadWholeChunkedSlowly", "Http1Connection.ReadWholeSlowly", "Http1Connection.Refuse", "Http1Connection.RunAsync", "Http1Connection.WriteFileAsync",
    ];

    /// <summary>
    /// A stream object serves one request after the other, and who comes back to it too late would find another's. So nothing that waits has one, but with a claim to the request that it began with: what the server leaves for
    /// later is done for that one or not at all, whatever the order that things happen in. What handlers have, and what is written for them, has an <see cref="Exchange"/>, which is the same.
    /// </summary>
    [Fact]
    public void Nothing_waits_with_a_request_and_goes_on_with_another()
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static bool ServesAgain(Type type) => typeof(ExchangeCore).IsAssignableFrom(type) || typeof(IServesAgain).IsAssignableFrom(type);
        static bool IsMade(Type type) => type.IsDefined(typeof(CompilerGeneratedAttribute)); // what waits, and what is done later
        string[] withNone = [.. from assembly in (Assembly[])[s_engine, typeof(Evariops.Http.Quic.PacketKeys).Assembly]
                                from type in assembly.GetTypes()
                                where IsMade(type)
                                let fields = type.GetFields(All)
                                where fields.Any(static f => ServesAgain(f.FieldType)) && !fields.Any(static f => f.FieldType == typeof(Claim) || f.FieldType == typeof(Lane.Entry))
                                select $"{type.DeclaringType!.Name}.{type.Name.TrimStart('<').Split('>')[0]}"];
        Assert.Equal(s_goOnWithTheSame.Order(StringComparer.Ordinal), withNone.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// What may still have a thread wait for another. None of it is of HTTP/3, nor of a connection of QUIC: what is done to one goes by its <see cref="Lane"/>. This only ever gets shorter: what is new does without.
    /// </summary>
    private static readonly string[] s_mayWait =
    [
        // What is done for each request, or for each connection
        "ClientCounts: ConcurrentDictionary", "DotNetCryptography: ConcurrentBag", "FileCache: Lock", "HeldBytes: Monitor", "Http1Connection: Lock", "Http2Connection: Lock", "HttpServer: ConcurrentDictionary", "Sessions: Lock", "TlsPipe: Lock",

        // And as the server begins and ends, takes another certificate, or tells of a failure
        "DevelopmentCertificate: Thread", "HttpServer: Lock", "HttpServer: Task", "Journal: ConcurrentDictionary", "ServerIdentity: ConcurrentDictionary", "StandardError: Thread", "TlsCertificate: Lock",
    ];

    [Fact]
    public void Nothing_more_makes_a_thread_wait_for_another()
    {
        Assert.Equal(s_mayWait.Order(StringComparer.Ordinal), NoLocks.In(s_engine));
        Assert.Equal(["QuicEndpoint: ConcurrentDictionary", "UdpSocket: Lock"], NoLocks.In(typeof(Evariops.Http.Quic.PacketKeys).Assembly)); // a connection that begins or is over, and a path that takes smaller datagrams
        Assert.Equal(["AwsLcCryptography: Lazy"], NoLocks.In(typeof(Evariops.Http.Tls.AwsLcCryptography).Assembly)); // once
    }

    /// <summary>What is of the wire is nobody's to use: only these namespaces are public.</summary>
    [Fact]
    public void Only_these_namespaces_are_public() =>
        Assert.Equal(["Evariops.Http", "Evariops.Http.Files", "Evariops.Http.Hosting", "Evariops.Http.Tls", "Evariops.Http.WebSockets"],
            s_engine.GetExportedTypes().Select(static t => t.Namespace).Distinct().Order(StringComparer.Ordinal));
}
