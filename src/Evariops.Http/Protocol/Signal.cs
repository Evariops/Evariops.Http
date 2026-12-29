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
        IsAwaited = true;
        return new ValueTask(this, _core.Version);
    }

    /// <summary>Whoever waits goes on, before this returns unless it does so elsewhere.</summary>
    public void Set(Exception? error = null)
    {
        if (!IsAwaited)
            return;
        IsAwaited = false;
        if (error is null)
            _core.SetResult(true);
        else
            _core.SetException(error);
    }

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
