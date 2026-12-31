using Evariops.Http.Files;
using Evariops.Http.WebSockets;

namespace Evariops.Http;

/// <summary>
/// The ways to say what serves a path. A handler that waits for nothing is an <see cref="Action{T}"/>, <c>exchange => exchange.Response.Text("Hello!"u8)</c>, and one that does a <see cref="Handler"/>,
/// <c>async exchange => ...</c>. Each gives back what it was called on, for the next.
/// </summary>
/// <remarks>
/// <para>
/// Any other delegate is given what its parameters say, and its result is the response: <c>(int id) => $"User {id}"</c>. The code that does it is generated as the application is built, and is what one would write; a
/// handler that it does not understand is an error there. A parameter is, by its type and its name:
/// </para>
/// <list type="bullet">
/// <item>the <see cref="Exchange"/> itself, or a <see cref="CancellationToken"/>, which is <see cref="Exchange.ClientLeft"/>;</item>
/// <item>a parameter of the path that has its name, or else a value of the query: a <see cref="string"/>, a number, a <see cref="Guid"/>, an <see cref="Enum"/>, whatever is an <see cref="IParsable{TSelf}"/>, or
/// the bytes of the text as a <c>ReadOnlySpan&lt;byte&gt;</c>. One that is not what it has to be gets a 400 that says so, and so does one that is missing, unless it may be null or has a default value.
/// The query may not have it twice, which is a 400 too: an array of any of these, <c>string[] tag</c>, takes all that it has of that name;</item>
/// <item>the body of the request, in JSON: a type that is marked <c>[SimdJsonSerializable]</c>, or an array of them (<see cref="HttpRequest.ReadJsonAsync{T}(int)"/>).</item>
/// <item>a field or a cookie of the request, by <see cref="FromHeaderAttribute"/> and <see cref="FromCookieAttribute"/>: any of those texts.</item>
/// </list>
/// <para>
/// A result is a text, a <see cref="string"/> or its bytes as a <c>ReadOnlySpan&lt;byte&gt;</c>; bytes that are none, a <c>byte[]</c> or a <see cref="ReadOnlyMemory{T}"/>; or a type that is marked <c>[SimdJsonSerializable]</c>, many of them, a whole number or a <see cref="bool"/>, in JSON. A null is a
/// 404, if C# knows that the handler may return one (<c>User?</c>), and a failure if it does not (<c>User</c>); nothing at all is a 204. A <see cref="Reply"/> says another status, where something is or what is wrong, and a
/// <see cref="Reply{T}"/> has any of these values too. A <see cref="Task"/> or a <see cref="ValueTask"/> is waited for.
/// </para>
/// </remarks>
public static class Routes
{
    /// <summary>Adds a route.</summary>
    /// <typeparam name="T">What it is added to.</typeparam>
    /// <param name="routes">A server, or a router.</param>
    /// <param name="verb">The method it serves. One of GET serves HEAD too.</param>
    /// <param name="path">The path it serves, and its parameters: <c>/users/{id}</c>, <c>/files/{*path}</c> (<see cref="IRoutes.Add"/>).</param>
    /// <param name="handler">What serves it.</param>
    /// <returns>What it was added to.</returns>
    /// <exception cref="ArgumentException">It is no path: it does not begin with a slash, it has a query, an escape that is not whole, or braces that are no parameter. Or the method has it already.</exception>
    /// <exception cref="InvalidOperationException">Requests are served already: routes are added before.</exception>
    public static T Map<T>(this T routes, Verb verb, string path, Handler handler) where T : IRoutes
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(handler);
        routes.Add(verb, path, handler);
        return routes;
    }

    /// <summary>Adds a route whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T Map<T>(this T routes, Verb verb, string path, Action<Exchange> handler) where T : IRoutes
    {
        ArgumentNullException.ThrowIfNull(handler);
        return routes.Map(verb, path, exchange =>
        {
            handler(exchange);
            return default;
        });
    }

    /// <summary>Adds a route of GET, and of HEAD, whose response goes without its body.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapGet<T>(this T routes, string path, Handler handler) where T : IRoutes => routes.Map(Verb.Get, path, handler);

    /// <summary>Adds a route of GET, whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapGet<T>(this T routes, string path, Action<Exchange> handler) where T : IRoutes => routes.Map(Verb.Get, path, handler);

    /// <summary>Adds a route of POST.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPost<T>(this T routes, string path, Handler handler) where T : IRoutes => routes.Map(Verb.Post, path, handler);

    /// <summary>Adds a route of POST, whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPost<T>(this T routes, string path, Action<Exchange> handler) where T : IRoutes => routes.Map(Verb.Post, path, handler);

    /// <summary>Adds a route of PUT.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPut<T>(this T routes, string path, Handler handler) where T : IRoutes => routes.Map(Verb.Put, path, handler);

    /// <summary>Adds a route of PUT, whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPut<T>(this T routes, string path, Action<Exchange> handler) where T : IRoutes => routes.Map(Verb.Put, path, handler);

    /// <summary>Adds a route of DELETE.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapDelete<T>(this T routes, string path, Handler handler) where T : IRoutes => routes.Map(Verb.Delete, path, handler);

    /// <summary>Adds a route of DELETE, whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapDelete<T>(this T routes, string path, Action<Exchange> handler) where T : IRoutes => routes.Map(Verb.Delete, path, handler);

    /// <summary>Adds a route of PATCH.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPatch<T>(this T routes, string path, Handler handler) where T : IRoutes => routes.Map(Verb.Patch, path, handler);

    /// <summary>Adds a route of PATCH, whose handler has given its response once it returns.</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    public static T MapPatch<T>(this T routes, string path, Action<Exchange> handler) where T : IRoutes => routes.Map(Verb.Patch, path, handler);

    /// <summary>Adds a route whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Handler)"/>
    /// <exception cref="NotSupportedException">The generator that comes with the library did not run: the compiler is no recent one of C#, or was told not to.</exception>
    public static T Map<T>(this T routes, Verb verb, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

    /// <summary>Adds a route of GET whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Delegate)"/>
    public static T MapGet<T>(this T routes, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

    /// <summary>Adds a route of POST whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Delegate)"/>
    public static T MapPost<T>(this T routes, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

    /// <summary>Adds a route of PUT whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Delegate)"/>
    public static T MapPut<T>(this T routes, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

    /// <summary>Adds a route of DELETE whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Delegate)"/>
    public static T MapDelete<T>(this T routes, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

    /// <summary>Adds a route of PATCH whose handler is given what it asks for, and whose response is what it returns (<see cref="Routes"/>).</summary>
    /// <inheritdoc cref="Map{T}(T, Verb, string, Delegate)"/>
    public static T MapPatch<T>(this T routes, string path, Delegate handler) where T : IRoutes => throw NotGenerated(path);

#pragma warning disable RS0026 // two overloads whose last parameter may be left out: a call always says its handler, whose type tells them apart
    /// <summary>Adds a route of a WebSocket, over any version of HTTP. A client that asks for none is told so: a 426 over HTTP/1.1, or a 400.</summary>
    /// <typeparam name="T">What it is added to.</typeparam>
    /// <param name="routes">A server, or a router.</param>
    /// <param name="path">The path it serves, and its parameters (<see cref="IRoutes.Add"/>).</param>
    /// <param name="handler">What speaks with the client. The WebSocket ends with it.</param>
    /// <param name="context">How large its messages may be, when its client is asked whether it is there, and whether messages are compressed. Nothing: as it is by default.</param>
    /// <returns>What it was added to.</returns>
    /// <exception cref="ArgumentException">It is no path, or it has a route of GET already, which this is one of.</exception>
    /// <exception cref="InvalidOperationException">Requests are served already: routes are added before.</exception>
    public static T MapWebSocket<T>(this T routes, string path, Func<WebSocketLink, ValueTask> handler, WebSocketAcceptContext? context = null) where T : IRoutes
    {
        ArgumentNullException.ThrowIfNull(handler);
        return routes.MapGet(path, async exchange =>
        {
            using WebSocketLink socket = exchange.AcceptWebSocket(context);
            await handler(socket).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Adds a route of a WebSocket whose handler takes something of the request too, <c>(string room, [FromCookie] string session, WebSocketLink socket) => ...</c>: what the others may (<see cref="Routes"/>), but for the
    /// <see cref="Exchange"/>, whose request is over once there is a WebSocket. A client that does not send it is told so, and gets none.
    /// </summary>
    /// <inheritdoc cref="MapWebSocket{T}(T, string, Func{WebSocketLink, ValueTask}, WebSocketAcceptContext)"/>
    /// <exception cref="NotSupportedException">The generator that comes with the library did not run: the compiler is no recent one of C#, or was told not to.</exception>
    public static T MapWebSocket<T>(this T routes, string path, Delegate handler, WebSocketAcceptContext? context = null) where T : IRoutes => throw NotGenerated(path);
#pragma warning restore RS0026

    private static NotSupportedException NotGenerated(string path) =>
        new($"No code was generated for the handler of '{path}': the project has to be built with the generator of Evariops.Http, which comes with its package. Without it, a handler takes the Exchange alone.");

    /// <summary>Serves the files of a directory, and of those below it.</summary>
    /// <typeparam name="T">What it is added to.</typeparam>
    /// <param name="routes">A server, or a router.</param>
    /// <param name="path">What the paths of the files start with, <c>/files</c>: a slash may end it, and goes without saying.</param>
    /// <param name="directory">The directory: nothing outside of it is served, but what a link in it names.</param>
    /// <param name="cache">What keeps their contents, which may have those of other directories too. Without one, they get one of their own, of 64 MiB.</param>
    /// <param name="cacheControl">
    /// How long a client may go on with a file that it has, as <c>cache-control</c> says it. By default it asks each time whether the file has changed, and is not sent it again when it has not. Files whose names
    /// change with their contents need not be asked for again: <c>public, max-age=31536000, immutable</c>. With null nothing is said, and a browser then asks for none that has not changed in a long time.
    /// </param>
    /// <returns>What it was added to.</returns>
    /// <exception cref="ArgumentException">It is no path, or no value of a field.</exception>
    public static T MapFiles<T>(this T routes, string path, string directory, FileCache? cache = null, string? cacheControl = "no-cache") where T : IRoutes
    {
        ArgumentNullException.ThrowIfNull(path);
        return routes.Map(Verb.Get, path.TrimEnd('/') + "/{*path}", StaticFiles.Of(directory, cache, cacheControl));
    }

    /// <summary>Gives routes that share the beginning of their paths: those of <c>MapGroup("/api")</c> are below <c>/api</c>, and <c>/</c> is that path itself.</summary>
    /// <param name="routes">A server, a router, or another group.</param>
    /// <param name="path">What their paths begin with. It may have parameters: <c>/users/{id}</c>.</param>
    /// <returns>Where to add them.</returns>
    /// <exception cref="ArgumentException">It does not begin with a slash.</exception>
    public static IRoutes MapGroup(this IRoutes routes, string path)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith('/'))
            throw new ArgumentException($"'{path}' is no path: it begins with a slash.", nameof(path));
        return new Group(routes, path.TrimEnd('/'));
    }

    private sealed class Group(IRoutes routes, string beginning) : IRoutes
    {
        public void Add(Verb verb, string path, Handler handler)
        {
            ArgumentNullException.ThrowIfNull(path);
            if (path.Length > 0 && !path.StartsWith('/'))
                throw new ArgumentException($"'{path}' is no path: it begins with a slash.", nameof(path));
            routes.Add(verb, path is "" or "/" && beginning.Length > 0 ? beginning : beginning + path, handler);
        }
    }
}
