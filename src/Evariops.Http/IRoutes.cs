namespace Evariops.Http;

/// <summary>What routes are added to: a server, or a router that another host serves. <see cref="Routes"/> has the ways to say it.</summary>
public interface IRoutes
{
    /// <summary>Adds a route. When several serve a path, the first that was added does. None is to be added once requests are served.</summary>
    /// <param name="verb">The method it serves. One of GET serves HEAD too.</param>
    /// <param name="path">
    /// The path it serves, or what the path starts with when this ends with a slash. It may be written as it is read, <c>/café</c>, or escaped, <c>/caf%C3%A9</c>. <c>*</c> is the server as a whole, for OPTIONS.
    /// </param>
    /// <param name="handler">What serves it.</param>
    /// <exception cref="ArgumentException">It is no path: it does not begin with a slash, it has a query, or an escape that is not whole.</exception>
    void Add(Verb verb, string path, Handler handler);
}
