using System.Net;
using Evariops.Http.Tls;

namespace Evariops.Http.Server.Bench;

/// <summary>The server that is measured. It tells its ports, and stops once nobody listens to it.</summary>
internal static class Serving
{
    public const string DotNet = "dotnet", AwsLc = "aws-lc";

    public static async Task<int> RunAsync(string cryptography, string identities)
    {
        TlsCertificate web = Read(identities, "web", TlsProfile.Web), strict = Read(identities, "strict", TlsProfile.Strict);
        byte[] large = new byte[64 * 1024], huge = new byte[1024 * 1024];
        Router router = new Router()
            .Map(Verb.Get, "/small", static exchange =>
            {
                exchange.Response.Send("text/plain"u8, "Hello, World!"u8);
                return default;
            })
            .Map(Verb.Get, "/large", exchange =>
            {
                exchange.Response.SendStatic("application/octet-stream"u8, large);
                return default;
            })
            .Map(Verb.Get, "/huge", exchange =>
            {
                exchange.Response.SendStatic("application/octet-stream"u8, huge);
                return default;
            });
        var options = new HttpServerOptions
        {
            Cryptography = cryptography == AwsLc ? AwsLcCryptography.Instance : TlsCryptography.DotNet,
            Limits = new() { MaxConcurrentConnections = 10_000, MaxConcurrentConnectionsPerAddress = 10_000 },
        };
        var here = new IPEndPoint(IPAddress.Loopback, 0);
        await using HttpServer server = new HttpServer(router, options).Listen(here).Listen(here, web).Listen(here, strict).ListenHttp3(here, web);
        server.Start();
        Console.WriteLine(string.Join(',', server.Addresses.Select(static a => a.Port)));
        await Console.In.ReadToEndAsync();
        return 0;
    }

    private static TlsCertificate Read(string directory, string name, TlsProfile profile) =>
        new(Path.Combine(directory, name + ".crt"), Path.Combine(directory, name + ".key"), profile);
}
