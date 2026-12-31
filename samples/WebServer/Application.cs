using System.Text;
using Evariops.Http;

namespace WebServer;

/// <summary>The application, apart from where it listens: a test builds the same.</summary>
public static class Application
{
    /// <param name="files">The directory that <c>/files</c> shows.</param>
    /// <param name="uploads">Where what clients send is kept.</param>
    /// <param name="options">Those of the server, when the defaults will not do.</param>
    public static HttpServer Build(string files, string uploads, HttpServerOptions? options = null)
    {
        var app = new HttpServer(options ?? new HttpServerOptions());
        var sessions = new Sessions();

        // A handler says what it needs, and returns its response
        app.MapGet("/hello/{name}", (string name) => $"Hello, {name}!");
        app.MapGet("/add", (int a, int b = 1) => a + b); // /add?a=41

        // Or it takes the exchange, which is the request and its response: here with bytes that are there already, the fastest there is
        app.MapGet("/hello", exchange => exchange.Response.Text("Hello!"u8));
        app.MapPost("/shout", async exchange =>
        {
            await exchange.Request.ReadWholeAsync(most: 64 * 1024);
            exchange.Response.Text(Encoding.UTF8.GetString(exchange.Request.Body).ToUpperInvariant());
        });

        app.MapFiles("/files", files);
        app.MapGroup("/notes").MapNotes();
        app.MapGroup("/session").MapSessions(sessions);
        app.MapGroup("/uploads").MapUploads(uploads);
        app.MapGroup("/live").MapLive();
        app.MapPages(sessions);
        return app;
    }
}
