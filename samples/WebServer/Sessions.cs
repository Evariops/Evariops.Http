using System.Collections.Concurrent;
using System.Security.Cryptography;
using Evariops.Http;

namespace WebServer;

/// <summary>Who has said their name, by a number that nobody can guess. A real application asks for more than a name, and forgets those that have been away for long.</summary>
internal sealed class Sessions
{
    public const string Cookie = "session";

    /// <summary>It is closed already, as cookies are here: over TLS or to this machine alone, unseen by scripts, and not sent for other sites.</summary>
    private static readonly CookieOptions s_day = new() { MaxAge = TimeSpan.FromDays(1) };

    private readonly ConcurrentDictionary<string, string> _names = new();

    /// <summary>Whose session it is, or null: it is of nobody.</summary>
    public string? NameOf(string? token) => token is null ? null : _names.GetValueOrDefault(token);

    public void Begin(HttpResponse response, string name)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _names[token] = name;
        response.AddCookie(Cookie, token, s_day);
    }

    public void End(HttpResponse response, string? token)
    {
        if (token is not null)
            _names.TryRemove(token, out _);
        response.DeleteCookie(Cookie, s_day);
    }
}

/// <summary>Cookies and headers, which a handler takes by their names as it does the rest.</summary>
internal static class SessionRoutes
{
    public static void MapSessions(this IRoutes routes, Sessions sessions)
    {
        routes.MapPost("/", (string name, Exchange exchange) => sessions.Begin(exchange.Response, name)); // /session?name=Ada. It returns nothing: a 204

        routes.MapGet("/", ([FromCookie(Sessions.Cookie)] string? token, [FromHeader("accept-language")] string? language) =>
            sessions.NameOf(token) is not { } name ? Reply.Problem(401, "Say your name first: POST /session?name=...")
                : Reply.Ok(language?.StartsWith("fr", StringComparison.OrdinalIgnoreCase) == true ? $"Bonjour, {name} !" : $"Hello, {name}!"));

        routes.MapDelete("/", ([FromCookie(Sessions.Cookie)] string? token, Exchange exchange) => sessions.End(exchange.Response, token));
    }
}
