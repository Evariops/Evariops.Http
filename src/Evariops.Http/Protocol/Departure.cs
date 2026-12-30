namespace Evariops.Http.Protocol;

/// <summary>That a client has left, for who asks to be told. Nothing is made before somebody does, and most requests are over before that. Any thread.</summary>
internal struct Departure
{
    private static readonly CancellationTokenSource s_gone = Gone();

    private CancellationTokenSource? _source;

    private static CancellationTokenSource Gone()
    {
        var gone = new CancellationTokenSource();
        gone.Cancel();
        return gone;
    }

    /// <summary>What is cancelled once the client has left.</summary>
    public CancellationToken Token => Take(out _).Token;

    /// <summary>The same, and whether it was made by this call.</summary>
    public CancellationTokenSource Take(out bool isNew)
    {
        isNew = false;
        if (Volatile.Read(ref _source) is { } source)
            return source;
        var made = new CancellationTokenSource();
        source = Interlocked.CompareExchange(ref _source, made, null);
        isNew = source is null;
        return source ?? made;
    }

    /// <summary>It has. Whoever waits for that goes on elsewhere, and not inside of this call.</summary>
    public void Tell()
    {
        if (Interlocked.Exchange(ref _source, s_gone) is { } source && source != s_gone)
            _ = source.CancelAsync();
    }

    /// <summary>The request is over: who asked is told nothing any more.</summary>
    public void Forget() => Volatile.Write(ref _source, null);
}
