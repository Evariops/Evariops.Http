using System.Net;
using Evariops.Http;

namespace WebServer;

/// <summary>Pages of HTML. What a client has had a say in is encoded before it is put there: it could be a script.</summary>
internal static class Pages
{
    public static void MapPages(this IRoutes routes, Sessions sessions)
    {
        routes.MapGet("/", ([FromCookie(Sessions.Cookie)] string? token) => Reply.Html(Home(sessions.NameOf(token) ?? "you")));
        routes.MapGet("/old", () => Reply.Redirect("/", 308));

        // What no other route has: the most precise one goes first, in whatever order they are added
        routes.MapGet("/{*path}", (string path) => Reply.Html(Page("Nothing here", $"<p>There is no <code>/{WebUtility.HtmlEncode(path)}</code>. <a href=\"/\">Go home</a>.</p>"), status: 404));
    }

    private static string Home(string name) => Page($"Hello, {WebUtility.HtmlEncode(name)}", """
        <ul>
          <li><a href="/hello/world">/hello/world</a> and <a href="/add?a=41">/add?a=41</a>: a handler that says what it needs</li>
          <li><a href="/notes">/notes</a>: an API in JSON</li>
          <li><a href="/session">/session</a>: a cookie, and the language of your browser</li>
          <li><a href="/add?a=many">/add?a=many</a>: what is wrong is said</li>
          <li><a href="/nowhere">/nowhere</a>: a page of its own for what there is not</li>
        </ul>
        <p>Events: <output id="events"></output></p>
        <p>WebSocket: <input id="said" placeholder="Say something"> <output id="heard"></output></p>
        <script>
          const events = new EventSource("/live/countdown?from=10");
          events.onmessage = e => { document.getElementById("events").textContent = e.data; if (e.data === "0") events.close(); };
          const socket = new WebSocket(location.origin.replace("http", "ws") + "/live/echo");
          socket.onmessage = e => document.getElementById("heard").textContent = e.data;
          document.getElementById("said").oninput = e => socket.readyState === WebSocket.OPEN && socket.send(e.target.value);
        </script>
        """);

    private static string Page(string title, string content) => $"""
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>{title}</title></head>
        <body><h1>{title}</h1>
        {content}
        </body>
        </html>
        """;
}
