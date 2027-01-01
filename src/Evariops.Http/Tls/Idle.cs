namespace Evariops.Http.Tls;

/// <summary>
/// Those of the same key that wait for somebody to use them: each serves one thread at a time, and nobody waits for one. There is a place for each processor, where a thread that runs there looks first. Who finds none makes another.
/// Any thread.
/// </summary>
internal sealed class Idle<T> : IDisposable where T : class, IDisposable
{
    private readonly T?[] _places = new T?[Environment.ProcessorCount];

    /// <summary>One that nobody else has, until it is given back. Null: there is none.</summary>
    public T? Take()
    {
        int place = Thread.GetCurrentProcessorId() % _places.Length;
        for (int i = 0; i < _places.Length; i++)
        {
            if (Volatile.Read(ref _places[place]) is not null && Interlocked.Exchange(ref _places[place], null) is { } one)
                return one;
            place = place + 1 == _places.Length ? 0 : place + 1;
        }

        return null;
    }

    /// <summary>It has served, and may again. One that has failed is not given back.</summary>
    public void Give(T one)
    {
        int place = Thread.GetCurrentProcessorId() % _places.Length;
        for (int i = 0; i < _places.Length; i++)
        {
            if (Volatile.Read(ref _places[place]) is null && Interlocked.CompareExchange(ref _places[place], one, null) is null)
                return;
            place = place + 1 == _places.Length ? 0 : place + 1;
        }

        one.Dispose(); // more threads were at it than there are processors
    }

    /// <summary>Those that wait. Nobody uses one any more, nor will: that is for whoever calls this to know.</summary>
    public void Dispose()
    {
        for (int i = 0; i < _places.Length; i++)
            Interlocked.Exchange(ref _places[i], null)?.Dispose();
    }
}
