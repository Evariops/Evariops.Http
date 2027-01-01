using System.Threading.Tasks.Sources;

namespace Evariops.Http.Protocol;

/// <summary>Something that one piece of code waits for at a time, and goes on where it is told.</summary>
internal sealed class Signal(bool goesOnElsewhere = false) : IValueTaskSource
{
    private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = goesOnElsewhere };

    public bool IsAwaited { get; private set; }

    public ValueTask Wait()
    {
        _core.Reset();
        _core.RunContinuationsAsynchronously = goesOnElsewhere;
        IsAwaited = true;
        return new ValueTask(this, _core.Version);
    }

    /// <summary>Whoever waits goes on, before this returns unless it does so elsewhere.</summary>
    public void Set()
    {
        if (!IsAwaited)
            return;
        IsAwaited = false;
        _core.SetResult(true);
    }

    /// <summary>Whoever waits does not any more, and goes on once <see cref="GoOn"/> is called. False: nobody does.</summary>
    public bool TryHoldBack()
    {
        bool isAwaited = IsAwaited;
        IsAwaited = false;
        return isAwaited;
    }

    /// <summary>Who was held back goes on.</summary>
    /// <param name="here">Whether that is before this returns, wherever else the others do so.</param>
    public void GoOn(bool here)
    {
        _core.RunContinuationsAsynchronously = !here;
        _core.SetResult(true);
    }

    /// <summary>The same, in vain: whoever waits is told why. That is made for it alone, and so it is asked for here: nobody waits most of the time, and each request has an end.</summary>
    /// <param name="of">What <paramref name="error"/> is given.</param>
    /// <param name="error">Why, or null: it was not in vain.</param>
    public void Fail<T>(T of, Func<T, Exception?> error)
    {
        if (!IsAwaited)
            return;
        if (error(of) is not { } why)
        {
            Set();
            return;
        }

        Fail(why);
    }

    /// <param name="why">What whoever waits is told.</param>
    /// <param name="here">As for <see cref="GoOn"/>.</param>
    public void Fail(Exception why, bool here = false)
    {
        IsAwaited = false;
        _core.RunContinuationsAsynchronously = !here && goesOnElsewhere;
        _core.SetException(why);
    }

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
