using System.Runtime.CompilerServices;

namespace Evariops.Http.Routing;

/// <summary>What serves some paths by one method.</summary>
/// <param name="Name">Its path as the application wrote it, for whoever watches over the server.</param>
/// <param name="Parameters">The names of what it takes from a path, in their order.</param>
/// <param name="Handler">What serves it.</param>
internal sealed record Route(string Name, byte[][] Parameters, Handler Handler);

/// <summary>The routes of the same paths, by their methods.</summary>
internal sealed class RouteMethods
{
    private readonly Route?[] _routes = new Route?[(int)Verb.Trace + 1];
    private bool _hasHead; // of its own, and not that of GET

    /// <summary>The methods that it has, a bit for each.</summary>
    private uint _verbs;

    /// <summary>The route of a method. When there is none, those that there are go with the others.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Route? Of(Verb verb, ref uint others)
    {
        Route? route = _routes[(int)verb];
        if (route is null)
            others |= _verbs;
        return route;
    }

    public void Add(Verb verb, Route route)
    {
        if (verb == Verb.Head ? _hasHead : _routes[(int)verb] is not null)
            throw new ArgumentException($"{verb.ToString().ToUpperInvariant()} {route.Name} is served already, by {_routes[(int)verb]!.Name}.");
        _routes[(int)verb] = route;
        _verbs |= 1u << (int)verb;
        if (verb == Verb.Head)
            _hasHead = true;
        else if (verb == Verb.Get && !_hasHead)
            _routes[(int)Verb.Head] = route;
        if (verb == Verb.Get)
            _verbs |= 1u << (int)Verb.Head;
    }
}

/// <summary>Where the parameters of a route are in the path of a request: the place of each in the upper half, and its length in the lower one. No path has more than 8 KB.</summary>
[InlineArray(Most)]
internal struct RouteValues
{
    /// <summary>The most that a route may have.</summary>
    public const int Most = 8;

    private uint _first;
}
