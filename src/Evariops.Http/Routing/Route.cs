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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Route? Of(Verb verb) => _routes[(int)verb];

    public void Add(Verb verb, Route route)
    {
        if (verb == Verb.Head ? _hasHead : _routes[(int)verb] is not null)
            throw new ArgumentException($"{verb.ToString().ToUpperInvariant()} {route.Name} is served already, by {_routes[(int)verb]!.Name}.");
        _routes[(int)verb] = route;
        if (verb == Verb.Head)
            _hasHead = true;
        else if (verb == Verb.Get && !_hasHead)
            _routes[(int)Verb.Head] = route;
    }

    /// <summary>Those that it has, a bit for each, to be told to a client that asks by another.</summary>
    public uint Verbs
    {
        get
        {
            uint verbs = 0;
            for (int i = 0; i < _routes.Length; i++)
                verbs |= _routes[i] is null ? 0 : 1u << i;
            return verbs;
        }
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
