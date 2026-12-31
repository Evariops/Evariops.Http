namespace Evariops.Http;

/// <summary>What routes are added to: a server, or a router that another host serves. <see cref="Routes"/> has the ways to say it.</summary>
public interface IRoutes
{
    /// <summary>Adds a route. When several serve a path, the most precise does (<see cref="Router"/>).</summary>
    /// <param name="verb">The method it serves. One of GET serves HEAD too.</param>
    /// <param name="path">
    /// The path it serves. A segment between braces is a parameter, <c>/users/{id}</c>, that takes whatever is there (<see cref="HttpRequest.TryGetParameter(ReadOnlySpan{byte}, out ReadOnlySpan{byte})"/>); and the last one takes all
    /// that is left of the path when it has a star, <c>/files/{*path}</c>. The rest may be written as it is read, <c>/café</c>, or escaped, <c>/caf%C3%A9</c>. <c>*</c> is the server as a whole, for OPTIONS.
    /// </param>
    /// <param name="handler">What serves it.</param>
    /// <exception cref="ArgumentException">It is no path: it does not begin with a slash, it has a query, an escape that is not whole, or braces that are no parameter. Or the method has it already.</exception>
    /// <exception cref="InvalidOperationException">Requests are served already: routes are added before.</exception>
    void Add(Verb verb, string path, Handler handler);
}
