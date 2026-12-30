namespace Evariops.Http.Routing;

/// <summary>
/// The routes that have parameters, by their segments. Of those that serve a path the most precise does: at the first segment where two differ, one that names it goes before one that takes any, and that one before
/// one that takes all that is left. No more of the tree is looked at than what a path of its depth can lead to, whatever the client sends.
/// </summary>
internal sealed class RouteTree
{
    private NameTable<RouteTree>? _names; // the next segment, by its name
    private RouteTree? _any;     // the same, whatever it is
    private RouteMethods? _here; // no other segment follows
    private RouteMethods? _rest; // whatever follows

    public void Add(RoutePath path, Verb verb, Route route)
    {
        RouteTree at = this;
        foreach (byte[]? segment in path.Segments)
        {
            if (segment is null)
            {
                at = at._any ??= new RouteTree();
                continue;
            }

            RouteTree? next = at._names?.Find(segment);
            if (next is null)
                (at._names ??= new()).Add(segment, next = new RouteTree());
            at = next;
        }

        (path.HasRest ? at._rest ??= new RouteMethods() : at._here ??= new RouteMethods()).Add(verb, route);
    }

    /// <summary>The route of a path by the method of its request, which is told where the parameters are.</summary>
    /// <param name="exchange">The request.</param>
    /// <param name="path">Its path.</param>
    /// <param name="at">The slash of the next segment, or the end.</param>
    /// <param name="count">The parameters that were taken before.</param>
    public Route? Find(Exchange exchange, ReadOnlySpan<byte> path, int at, int count)
    {
        for (RouteTree node = this; ;)
        {
            if (at == path.Length)
            {
                exchange.RestAt = at;
                return node._here?.Of(exchange.Verb);
            }

            int from = at + 1;
            RouteMethods? rest = node._rest;
            RouteTree? any = node._any;
            if (node._names is not null || any is not null)
            {
                int length = path[from..].IndexOf((byte)'/');
                if (length < 0)
                    length = path.Length - from;
                at = from + length;
                RouteTree? named = node._names?.Find(path.Slice(from, length));
                if (length == 0)
                    any = null;
                if (named is not null)
                {
                    if (any is null && rest is null)
                    {
                        node = named; // there is nothing to come back for
                        continue;
                    }

                    if (named.Find(exchange, path, at, count) is { } precise)
                        return precise;
                }

                if (any is not null)
                {
                    exchange.Values[count] = (uint)(from << 16 | length);
                    if (rest is null)
                    {
                        node = any;
                        count++;
                        continue;
                    }

                    if (any.Find(exchange, path, at, count + 1) is { } found)
                        return found;
                }
            }

            if (rest?.Of(exchange.Verb) is not { } all)
                return null;
            exchange.Values[count] = (uint)(from << 16 | path.Length - from);
            exchange.RestAt = from;
            return all;
        }
    }

    /// <summary>The methods of all the routes that a path has here, a bit for each.</summary>
    public uint VerbsOf(ReadOnlySpan<byte> path)
    {
        if (path.IsEmpty)
            return _here?.Verbs ?? 0;
        int length = path[1..].IndexOf((byte)'/');
        if (length < 0)
            length = path.Length - 1;
        ReadOnlySpan<byte> left = path[(length + 1)..];
        return (_names?.Find(path.Slice(1, length))?.VerbsOf(left) ?? 0) | (length > 0 ? _any?.VerbsOf(left) ?? 0 : 0) | (_rest?.Verbs ?? 0);
    }
}
