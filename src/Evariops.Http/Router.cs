using System.Text;
using Evariops.Http.Routing;

namespace Evariops.Http;

/// <summary>
/// Finds what serves a request, by its path and its method. Of the routes that serve a path, the most precise does, in whatever order they were added: <c>/users/me</c> goes before <c>/users/{id}</c>, and that one
/// before <c>/users/{*path}</c>. However a client writes a path, it is the same one here (<see cref="HttpRequest.Path"/>).
/// </summary>
public sealed class Router : IRoutes
{
    private readonly NameTable<RouteMethods> _names = new(); // the paths without parameters, whole
    private RouteTree? _patterns; // the others
    private bool _isServing;

    /// <inheritdoc/>
    void IRoutes.Add(Verb verb, string path, Handler handler)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)verb, (int)Verb.Trace, nameof(verb));
        if (_isServing)
            throw new InvalidOperationException($"The route '{path}' comes too late: requests are served already. Add it before the server starts.");
        RoutePath parsed = RoutePath.Parse(path);
        var route = new Route(path, parsed.Parameters, handler);
        if (parsed.Name is not { } name)
        {
            (_patterns ??= new RouteTree()).Add(parsed, verb, route);
            return;
        }

        RouteMethods? methods = _names.Find(name);
        if (methods is null)
            _names.Add(name, methods = new RouteMethods());
        methods.Add(verb, route);
    }

    /// <summary>Requests come from here on, on any thread, and look for their routes without waiting for anybody: there is none to be added any more.</summary>
    internal void Close()
    {
        if (!_isServing)
            _isServing = true;
    }

    internal ValueTask Serve(ExchangeCore exchange)
    {
        if (exchange.HasWrongPath)
        {
            exchange.Respond(400);
            return default;
        }

        ReadOnlySpan<byte> path = exchange.Path;
        uint others = 0;
        if (_names.Find(path)?.Of(exchange.Verb, ref others) is { } route)
        {
            exchange.RestAt = path.Length;
            if (exchange.IsWatched)
                exchange.Route = route;
            return route.Handler(new Exchange(exchange));
        }

        if (path is [(byte)'/', ..] && _patterns?.Find(exchange, path, 0, 0, ref others) is { } found)
        {
            exchange.Route = found;
            return found.Handler(new Exchange(exchange));
        }

        Refuse(exchange, path, others);
        return default;
    }

    private static void Refuse(ExchangeCore exchange, ReadOnlySpan<byte> path, uint allowed)
    {
        exchange.RestAt = 0;
        if (exchange.Verb == Verb.Other)
        {
            exchange.Respond(501); // known neither here nor anywhere in this server
            return;
        }

        if (allowed != 0)
        {
            // The path is known, and not by this method: the client is told those it has (RFC 9110, 15.5.6)
            exchange.AddKnown("allow"u8, Encoding.ASCII.GetBytes(string.Join(", ", Enum.GetValues<Verb>().Where(v => (allowed & 1u << (int)v) != 0).Select(static v => v.ToString().ToUpperInvariant()))));
            exchange.Respond(405);
        }
        else if (exchange.Verb == Verb.Options && path.SequenceEqual("*"u8))
        {
            exchange.Respond(204); // of the server as a whole, which answers
        }
        else
        {
            exchange.Respond(404);
        }
    }
}
