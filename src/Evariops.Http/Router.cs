using Evariops.Http.Protocol;

namespace Evariops.Http;

/// <summary>
/// Routes by the first segment of the path. One that ends with a slash serves whatever follows (<see cref="Exchange.Rest"/>), any other one the
/// path itself. When several serve a path, the first that was added does. However a client writes a path, it is the same one here (<see cref="Exchange.Path"/>).
/// </summary>
public sealed class Router : IRoutes
{
    private sealed record Route(byte[] Path, Verb Verb, Handler Handler, string Name);

    private readonly Route[][] _places = [.. Enumerable.Repeat<Route[]>([], 64)];

    /// <inheritdoc/>
    void IRoutes.Add(Verb verb, string path, Handler handler)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(handler);
        byte[] bytes = path == "*" ? [(byte)'*'] : UriText.PathOf(path) ?? throw new ArgumentException($"'{path}' is no path.", nameof(path));
        int place = PlaceOf(FirstSegment(bytes));
        _places[place] = [.. _places[place], new Route(bytes, verb, handler, path)];
    }

    private static ReadOnlySpan<byte> FirstSegment(ReadOnlySpan<byte> path)
    {
        int end = path.Length > 1 ? path[1..].IndexOf((byte)'/') : -1;
        return end < 0 ? path : path[..(end + 1)];
    }

    private static int PlaceOf(ReadOnlySpan<byte> segment) => (segment.Length * 7 + segment[^1] * 3 + segment[segment.Length / 2]) & 63;

    internal ValueTask Serve(Exchange exchange)
    {
        if (exchange.HasWrongPath)
        {
            exchange.Respond(400);
            return default;
        }

        ReadOnlySpan<byte> path = exchange.Path;
        bool isPathKnown = false;
        foreach (Route route in _places[PlaceOf(FirstSegment(path))])
        {
            ReadOnlySpan<byte> known = route.Path;
            if (known[^1] == '/' && known.Length > 1 ? !path.StartsWith(known) : !path.SequenceEqual(known))
                continue;
            isPathKnown = true;
            if (route.Verb != exchange.Verb && !(exchange.Verb == Verb.Head && route.Verb == Verb.Get))
                continue;
            exchange.RestAt = known.Length;
            if (exchange.IsWatched)
                exchange.Route = route.Name;
            return route.Handler(exchange);
        }

        if (exchange.Verb == Verb.Other)
            exchange.Respond(501); // known neither here nor anywhere in this server
        else if (isPathKnown)
            RefuseVerb(exchange, path);
        else if (exchange.Verb == Verb.Options && path.SequenceEqual("*"u8))
            exchange.Respond(204); // of the server as a whole, which answers
        else
            exchange.Respond(404);
        return default;
    }

    /// <summary>The path is known, and not by this method: the client is told those it has (RFC 9110, 15.5.6).</summary>
    private void RefuseVerb(Exchange exchange, ReadOnlySpan<byte> path)
    {
        var allowed = new List<Verb>();
        foreach (Route route in _places[PlaceOf(FirstSegment(path))])
        {
            if (!IsOf(route, path))
                continue;
            Add(route.Verb);
            if (route.Verb == Verb.Get)
                Add(Verb.Head);
        }

        exchange.AddHeader("allow"u8, System.Text.Encoding.ASCII.GetBytes(string.Join(", ", allowed.Select(static v => v.ToString().ToUpperInvariant()))));
        exchange.Respond(405);

        void Add(Verb verb)
        {
            if (!allowed.Contains(verb))
                allowed.Add(verb);
        }
    }

    private static bool IsOf(Route route, ReadOnlySpan<byte> path)
    {
        ReadOnlySpan<byte> known = route.Path;
        return known[^1] == '/' && known.Length > 1 ? path.StartsWith(known) : path.SequenceEqual(known);
    }
}
