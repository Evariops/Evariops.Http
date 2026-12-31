using Evariops.Http;
using Evariops.Http.Tls;
using WebServer;

// A small application that shows what there is, a file for each subject: Application.cs has the routes, and the tests beside this project ask them without a network.
// dotnet run -- ~/Pictures: the directory that /files shows, this one by default

string files = args is [var directory, ..] ? directory : Directory.GetCurrentDirectory();
DirectoryInfo uploads = Directory.CreateTempSubdirectory("evariops-uploads-");

await using HttpServer app = HttpServer.CreateBuilder()
    .Listen("http://localhost:8080", "https://localhost:8443")
    .UseCertificate(TlsCertificate.ForDevelopment()) // made the first time, and kept in this account
    .UseHttp3()
    .Configure(options =>
    {
        options.LogsRequests = true;
        options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
    })
    .Build();

app.MapApplication(files, uploads.FullName);
await app.RunAsync(); // until Ctrl+C
uploads.Delete(recursive: true);
