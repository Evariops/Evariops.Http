using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Evariops.Http.Hosting;

/// <summary>
/// Who is known by a number. Any thread finds, adds and takes away, and none waits for another: each place is the head of a chain that nobody changes, and who adds or takes away puts another in its place by one exchange. He
/// does so again when somebody else was before him.
/// </summary>
/// <remarks>
/// A place whose chain gets long becomes sixteen, by one exchange too, and stays so. Thus a number has one place at any time, wherever that is: there is never a second one for it, not even for a moment while others add. What a
/// number falls on is a secret of this table: whoever chooses his own cannot have many on one place.
/// </remarks>
/// <typeparam name="T">What is found.</typeparam>
internal sealed class KeyTable<T> where T : class
{
    private const int LogFirst = 10, LogNext = 4, Longest = 8;

    private sealed class Link(ulong key, T value, Link? next)
    {
        public readonly ulong Key = key;
        public readonly T Value = value;
        public readonly Link? Next = next;
        public readonly int Length = next is null ? 1 : next.Length + 1;
    }

    /// <summary>A chain, or the places that it has become. One of the two, or none when nobody is there.</summary>
    private struct Place
    {
        public object? Held;
    }

    private readonly Place[] _first = new Place[1 << LogFirst];
    private readonly ulong _secret, _other;

    public KeyTable()
    {
        Span<byte> secrets = stackalloc byte[2 * sizeof(ulong)];
        RandomNumberGenerator.Fill(secrets);
        _secret = BitConverter.ToUInt64(secrets);
        _other = BitConverter.ToUInt64(secrets[sizeof(ulong)..]) | 1;
    }

    private ulong BitsOf(ulong key) => Math.BigMul(key ^ _secret, _other, out ulong low) ^ low;

    /// <summary>The place of these bits, past all those that have become sixteen. Gives what is there.</summary>
    /// <param name="bits">The bits of the number. Those that have not led there yet are left, the first ones on top.</param>
    /// <param name="left">How many are left.</param>
    /// <param name="chain">What is there.</param>
    private ref object? PlaceOf(ref ulong bits, out int left, out Link? chain)
    {
        ref object? held = ref _first[bits >> (64 - LogFirst)].Held;
        bits <<= LogFirst;
        left = 64 - LogFirst;
        object? there;
        while ((there = Volatile.Read(ref held)) is Place[] more)
        {
            held = ref more[bits >> (64 - LogNext)].Held;
            bits <<= LogNext;
            left -= LogNext;
        }

        chain = (Link?)there;
        return ref held;
    }

    private static Link? LinkOf(Link? chain, ulong key)
    {
        while (chain is not null && chain.Key != key)
            chain = chain.Next;
        return chain;
    }

    /// <summary>What has this number, or null.</summary>
    public T? Find(ulong key)
    {
        ulong bits = BitsOf(key);
        PlaceOf(ref bits, out _, out Link? chain);
        return LinkOf(chain, key)?.Value;
    }

    public bool TryFind(ulong key, [NotNullWhen(true)] out T? value) => (value = Find(key)) is not null;

    /// <summary>Gives what has this number already, or else <paramref name="value"/>, which has it from now on.</summary>
    public T GetOrAdd(ulong key, T value)
    {
        while (true)
        {
            ulong bits = BitsOf(key);
            ref object? place = ref PlaceOf(ref bits, out int left, out Link? chain);
            if (LinkOf(chain, key) is { } there)
                return there.Value;
            var with = new Link(key, value, chain);
            object held = with.Length > Longest && left >= LogNext ? Spread(with, 64 - left) : with;
            if (ReferenceEquals(Interlocked.CompareExchange(ref place, held, chain), chain))
                return value;
        }
    }

    /// <summary>The same ones, in sixteen places.</summary>
    /// <param name="chain">All that are in this one.</param>
    /// <param name="used">How many bits led to it.</param>
    private Place[] Spread(Link chain, int used)
    {
        var places = new Place[1 << LogNext];
        for (Link? link = chain; link is not null; link = link.Next)
        {
            ref object? held = ref places[(BitsOf(link.Key) << used) >> (64 - LogNext)].Held;
            held = new Link(link.Key, link.Value, (Link?)held);
        }

        return places;
    }

    /// <summary>Takes this one away, if it has that number still. False: it does not.</summary>
    public bool Remove(ulong key, T value)
    {
        while (true)
        {
            ulong bits = BitsOf(key);
            ref object? place = ref PlaceOf(ref bits, out _, out Link? chain);
            if (LinkOf(chain, key) is not { } found || !ReferenceEquals(found.Value, value))
                return false;
            Link? rest = found.Next;
            for (Link link = chain!; link != found; link = link.Next!)
                rest = new Link(link.Key, link.Value, rest);
            if (ReferenceEquals(Interlocked.CompareExchange(ref place, rest, chain), chain))
                return true;
        }
    }

    /// <summary>How many there are. All places are looked at for that.</summary>
    public int Count => All().Count();

    /// <summary>All that are there from the beginning of this to its end, each once, and maybe some of those that come or go meanwhile.</summary>
    public IEnumerable<T> All() => All(_first);

    private static IEnumerable<T> All(Place[] places)
    {
        for (int i = 0; i < places.Length; i++)
        {
            object? held = Volatile.Read(ref places[i].Held);
            if (held is Place[] more)
            {
                foreach (T value in All(more))
                    yield return value;
            }

            for (var link = held as Link; link is not null; link = link.Next)
                yield return link.Value;
        }
    }
}
