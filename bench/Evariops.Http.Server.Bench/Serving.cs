using System.Net;
using System.Reflection;
using Evariops.Http.Quic;
using Evariops.Http.Tls;

namespace Evariops.Http.Server.Bench;

/// <summary>The server that is measured. It tells its ports, and stops once nobody listens to it.</summary>
internal static class Serving
{
    public static async Task<int> RunAsync(string identities)
    {
        // Were it renamed in src/, the server would have .NET's again, and nobody would see
        if (typeof(RecordKeys).GetField("_cipher", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(AesGcm) || typeof(AesGcm).Assembly != typeof(Serving).Assembly)
            throw new InvalidOperationException("The records are not of the cryptography that is chosen.");
        TlsCertificate web = Read(identities, "web", TlsProfile.Web), strict = Read(identities, "strict", TlsProfile.Strict);
        byte[] large = new byte[64 * 1024], huge = new byte[1024 * 1024];
        Router router = new Router()
            .Map(Verb.Get, "/small", static exchange =>
            {
                exchange.Respond("text/plain"u8, "Hello, World!"u8);
                return default;
            })
            .Map(Verb.Get, "/large", exchange =>
            {
                exchange.RespondWith("application/octet-stream"u8, large);
                return default;
            })
            .Map(Verb.Get, "/huge", exchange =>
            {
                exchange.RespondWith("application/octet-stream"u8, huge);
                return default;
            });
        var here = new IPEndPoint(IPAddress.Loopback, 0);
        await using HttpServer server = new HttpServer(router, new HttpServerOptions { MaxConnections = 10_000, MaxConnectionsPerAddress = 10_000, Failed = Console.Error.WriteLine })
            .Listen(here).Listen(here, web).Listen(here, strict).ListenHttp3(here, web);
        server.Start();
        Console.WriteLine(string.Join(',', server.Addresses.Select(static a => a.Port)));
        await Console.In.ReadToEndAsync();
        return 0;
    }

    private static TlsCertificate Read(string directory, string name, TlsProfile profile) =>
        new(Path.Combine(directory, name + ".crt"), Path.Combine(directory, name + ".key"), offersHttp2: true, profile);
}
