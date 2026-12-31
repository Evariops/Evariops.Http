using Evariops.Http;
using Evariops.Http.Tls;
using WebServer;

// A small application that shows what there is, a file for each subject: Application.cs has the routes, and the tests beside this project ask them without a network.
// dotnet run -- ~/Pictures: the directory that /files shows, this one by default

string files = args is [var directory, ..] ? directory : Directory.GetCurrentDirectory();
DirectoryInfo uploads = Directory.CreateTempSubdirectory("evariops-uploads-");

await using HttpServer app = Application.Build(files, uploads.FullName, new HttpServerOptions
{
    LogsRequests = true,
    Limits = new() { MaxRequestBodySize = 100 * 1024 * 1024 },
});

app.Listen("http://localhost:8080");
if (TlsKeyExchanges.X25519MLKem768.IsSupported) // on a system that is too old for it, this is served in clear alone
{
    app.Listen("https://localhost:8443", TlsKeyExchanges.X25519MLKem768, TlsCertificate.ForDevelopment()); // made the first time, and kept in this account
    app.UseHttp3();
}

await app.RunAsync(); // until Ctrl+C
uploads.Delete(recursive: true);
