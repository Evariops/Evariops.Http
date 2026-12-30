using Evariops.Http.Files;

namespace Evariops.Http;

/// <summary>
/// The ways to say what serves a path. A handler that waits for nothing is an <see cref="Action{T}"/>, <c>exchange => exchange.Text("Hello!"u8)</c>, and one that does a <see cref="Handler"/>,
/// <c>async exchange => ...</c>. Each gives back what it was called on, for the next.
/// </summary>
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

    /// <summary>Serves the files of a directory, and of those below it.</summary>
    /// <typeparam name="T">What it is added to.</typeparam>
    /// <param name="routes">A server, or a router.</param>
    /// <param name="path">What the paths of the files start with, <c>/files</c>: a slash may end it, and goes without saying.</param>
    /// <param name="directory">The directory: nothing outside of it is served, but what a link in it names.</param>
    /// <param name="cache">What keeps their contents, which may have those of other directories too. Without one, they get one of their own, of 64 MiB.</param>
    /// <returns>What it was added to.</returns>
    /// <exception cref="ArgumentException">It is no path.</exception>
    public static T MapFiles<T>(this T routes, string path, string directory, FileCache? cache = null) where T : IRoutes
    {
        ArgumentNullException.ThrowIfNull(path);
        return routes.Map(Verb.Get, path.TrimEnd('/') + "/{*path}", StaticFiles.Of(directory, cache));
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
