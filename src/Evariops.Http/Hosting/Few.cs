namespace Evariops.Http.Hosting;

/// <summary>
/// What there are few of, each by what it is for: one is made the first time that it is asked for, and there as long as this is. They are looked at one after the other, in an array that nobody changes: one more is another
/// array, in its place by one exchange. Any thread, and none waits for another.
/// </summary>
internal sealed class Few<TKey, T> where TKey : notnull where T : class
{
    private (TKey Key, T Value)[] _all = [];

    /// <summary>Those that there are now.</summary>
    public ReadOnlySpan<(TKey Key, T Value)> All => Volatile.Read(ref _all);

    /// <summary>The one that there is for this, or null.</summary>
    public T? Find(TKey key)
    {
        foreach (ref readonly (TKey Key, T Value) one in All)
        {
            if (EqualityComparer<TKey>.Default.Equals(one.Key, key))
                return one.Value;
        }

        return null;
    }

    /// <summary>The one that there is for this, which is made if there is none. Of two threads that make one at once, one has made it for nothing.</summary>
    /// <param name="key">What it is for.</param>
    /// <param name="make">Makes it.</param>
    /// <param name="of">What that takes.</param>
    public T GetOrAdd<TOf>(TKey key, Func<TKey, TOf, T> make, TOf of)
    {
        T? made = null;
        while (true)
        {
            (TKey Key, T Value)[] all = Volatile.Read(ref _all);
            if (Find(key) is { } there)
            {
                (made as IDisposable)?.Dispose();
                return there;
            }

            made ??= make(key, of);
            if (Interlocked.CompareExchange(ref _all, [.. all, (key, made)], all) == all)
                return made;
        }
    }
}
