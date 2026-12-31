using System.Net;
using Evariops.Http.Tls;

namespace Evariops.Http.Server.Bench;

/// <summary>The server that is measured. It tells its ports, and stops once nobody listens to it.</summary>
internal static class Serving
{
    public const string DotNet = "dotnet", AwsLc = "aws-lc";

    public static async Task<int> RunAsync(string cryptography, string identities)
    {
        TlsCertificate web = Read(identities, "web"), cnsa = Read(identities, "cnsa");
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
        HttpServerBuilder builder = HttpServer.CreateBuilder().Listen("http://127.0.0.1:0", "https://127.0.0.1:0", "https://127.0.0.1:0").ListenHttp3("https://127.0.0.1:0").UseRouter(router).UseCertificate(web, cnsa)
            .Configure(static options => (options.Limits.MaxConcurrentConnections, options.Limits.MaxConcurrentConnectionsPerAddress) = (10_000, 10_000));
        await using HttpServer server = (cryptography == AwsLc ? builder.UseAwsLc() : builder).Build();
        server.Start();
        Console.WriteLine(string.Join(',', server.Addresses.Select(static a => a.Port)));
        await Console.In.ReadToEndAsync();
        return 0;
    }

    private static TlsCertificate Read(string directory, string name) => new(Path.Combine(directory, name + ".crt"), Path.Combine(directory, name + ".key"));
}
