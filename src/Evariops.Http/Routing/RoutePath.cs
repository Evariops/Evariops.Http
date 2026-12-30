using System.Text;
using Evariops.Http.Protocol;

namespace Evariops.Http.Routing;

/// <summary>A path as the application writes it, cut in segments: <c>/users/{id}/files/{*path}</c>.</summary>
internal sealed class RoutePath
{
    /// <summary>Its segments, in the normal form that those of a request have, or null for a parameter. The rest is not one of them.</summary>
    public required byte[]?[] Segments { get; init; }

    /// <summary>The names of the parameters, that of the rest included.</summary>
    public required byte[][] Parameters { get; init; }

    /// <summary>Whether it ends with a parameter that takes all that is left.</summary>
    public required bool HasRest { get; init; }

    /// <summary>The path itself, when it has no parameter.</summary>
    public required byte[]? Name { get; init; }

    /// <exception cref="ArgumentException">It is no path.</exception>
    public static RoutePath Parse(string path)
    {
        if (!path.Contains('{') && !path.Contains('}'))
        {
            byte[] name = path == "*" ? "*"u8.ToArray() : UriText.PathOf(path) ?? throw Wrong(path, "it begins with a slash, has no query, and its escapes are whole");
            return new RoutePath { Segments = [], Parameters = [], HasRest = false, Name = name };
        }

        if (!path.StartsWith('/'))
            throw Wrong(path, "it begins with a slash");
        var segments = new List<byte[]?>();
        var parameters = new List<string>();
        string[] pieces = path[1..].Split('/');
        for (int i = 0; i < pieces.Length; i++)
        {
            string piece = pieces[i];
            if (!piece.Contains('{') && !piece.Contains('}'))
            {
                segments.Add(NameOf(piece) ?? throw Wrong(path, $"'{piece}' is no name in a path"));
                continue;
            }

            bool isRest = piece.StartsWith("{*", StringComparison.Ordinal);
            string name = piece is ['{', .., '}'] ? piece[1..^1].TrimStart('*') : "";
            if (name.Length == 0 || !name.All(static c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                throw Wrong(path, $"'{piece}' is no parameter, which has a name between braces, {{id}}, and its segment for itself. What it may be is for its handler to say");
            if (isRest && i < pieces.Length - 1)
                throw Wrong(path, $"'{piece}' takes all that follows, and is the last");
            if (parameters.Contains(name))
                throw Wrong(path, $"it has '{name}' twice");
            parameters.Add(name);
            if (parameters.Count > RouteValues.Most)
                throw Wrong(path, $"it has more than {RouteValues.Most} parameters");
            if (!isRest)
                segments.Add(null);
        }

        return new RoutePath { Segments = [.. segments], Parameters = [.. parameters.Select(Encoding.UTF8.GetBytes)], HasRest = segments.Count < pieces.Length, Name = null };
    }

    /// <summary>One segment in its normal form. Null when it would not stay one: requests that have it come without it.</summary>
    private static byte[]? NameOf(string segment) => segment is "." or ".." || UriText.PathOf("/" + segment) is not { } path || path.AsSpan(1).IndexOf((byte)'/') >= 0 ? null : path[1..];

    private static ArgumentException Wrong(string path, string why) => new($"'{path}' is no path of a route: {why}.", nameof(path));
}
