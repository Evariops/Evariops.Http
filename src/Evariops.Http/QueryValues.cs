namespace Evariops.Http;

/// <summary>The values that a query has under one name (<see cref="HttpRequest.GetQueryValues"/>), in the order that they came: <c>foreach (ReadOnlySpan&lt;byte> tag in request.GetQueryValues("tag"u8))</c>.</summary>
/// <remarks>Each is looked for as it is asked for, in the memory of the server: what has to last longer is copied.</remarks>
public ref struct QueryValues
{
    private readonly ReadOnlySpan<byte> _name;
    private ReadOnlySpan<byte> _left; // of the query

    internal QueryValues(ReadOnlySpan<byte> query, ReadOnlySpan<byte> name)
    {
        _left = query;
        _name = name;
    }

    /// <summary>The value, as <see cref="HttpRequest.TryGetQuery(ReadOnlySpan{byte}, out ReadOnlySpan{byte})"/> gives it.</summary>
    public ReadOnlySpan<byte> Current { get; private set; }

    /// <summary>These values, for <c>foreach</c>.</summary>
    public readonly QueryValues GetEnumerator() => this;

    /// <summary>Goes to the next one.</summary>
    /// <returns>False when there is none.</returns>
    public bool MoveNext()
    {
        if (!TryNext(ref _left, _name, out ReadOnlySpan<byte> value))
            return false;
        Current = HttpRequest.UnescapeForm(value);
        return true;
    }

    /// <summary>The next value of a name, as it was sent, and what is left of the query behind it.</summary>
    internal static bool TryNext(scoped ref ReadOnlySpan<byte> query, scoped ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        while (!query.IsEmpty)
        {
            int end = query.IndexOf((byte)'&');
            ReadOnlySpan<byte> pair = end < 0 ? query : query[..end];
            query = end < 0 ? default : query[(end + 1)..];
            if (pair.StartsWith(name) && (pair.Length == name.Length || pair[name.Length] == '='))
            {
                value = pair.Length == name.Length ? default : pair[(name.Length + 1)..];
                return true;
            }

            if (HasEscapedName(pair, name))
            {
                value = pair.IndexOf((byte)'=') is >= 0 and var equals ? pair[(equals + 1)..] : default;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Whether a pair has this name, written with escapes. There is one where the two begin to differ, or it has another: that is seen at once of most.</summary>
    private static bool HasEscapedName(ReadOnlySpan<byte> pair, ReadOnlySpan<byte> name)
    {
        int at = 0;
        while (at < pair.Length && at < name.Length && pair[at] == name[at])
            at++;
        if (at >= pair.Length || pair[at] is not ((byte)'%' or (byte)'+'))
            return false;
        int equals = pair.IndexOf((byte)'=');
        return HttpRequest.UnescapeForm(equals < 0 ? pair : pair[..equals]).SequenceEqual(name);
    }
}
