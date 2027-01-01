using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace Evariops.Http.Hosting;

/// <summary>What many threads give, and one task takes, one after the other and in the order that they were given. Nobody waits but that one, and only for something to come.</summary>
/// <typeparam name="T">What is given.</typeparam>
internal sealed class Handover<T> : IValueTaskSource where T : class
{
    private sealed class Item(T? value)
    {
        public readonly T? Value = value; // null: it is the end, and nothing comes after it
        public Item? Next;                // that was given before it; and once it was taken, after it
    }

    private static readonly Item s_waits = new(null);

    private Item? _given; // the last. Null: there is none; and s_waits: there is none, and the other side waits for one
    private Item? _next;  // of who takes: the first of those that it has taken from there
    private ManualResetValueTaskSourceCore<bool> _comes = new() { RunContinuationsAsynchronously = true }; // who gives something has other things to do

    /// <summary>Gives one more. False: nobody takes any more.</summary>
    public bool TryGive(T one) => TryPut(new Item(one));

    /// <summary>Nothing more is given. What was is still to be taken.</summary>
    public void Close() => TryPut(new Item(null));

    private bool TryPut(Item item)
    {
        while (true)
        {
            Item? last = Volatile.Read(ref _given);
            if (last is { Value: null } && last != s_waits)
                return false;
            item.Next = last == s_waits ? null : last;
            if (Interlocked.CompareExchange(ref _given, item, last) != last)
                continue;
            if (last == s_waits)
                _comes.SetResult(true);
            return true;
        }
    }

    /// <summary>The next one. Null: it is closed, and there is none left. One at a time takes.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<T?> TakeAsync()
    {
        while (true)
        {
            T? one = TryTake(out bool isOver);
            if (one is not null || isOver)
                return one;
            _comes.Reset();
            if (Interlocked.CompareExchange(ref _given, s_waits, null) is null)
                await new ValueTask(this, _comes.Version).ConfigureAwait(false);
        }
    }

    /// <summary>The next one, if there is one now. One at a time takes.</summary>
    public T? TryTake() => TryTake(out _);

    private T? TryTake(out bool isOver)
    {
        isOver = false;
        if (_next is null)
        {
            Item? last;
            do
            {
                last = Volatile.Read(ref _given);
                if (last is { Value: null })
                {
                    isOver = last != s_waits && last.Next is null;
                    Item end = last;
                    last = end.Next; // and the end stays there, for who gives something to see
                    if (last is not null)
                        end.Next = null;
                    break;
                }
            }
            while (last is not null && Interlocked.CompareExchange(ref _given, null, last) != last);

            while (last is not null)
                (last.Next, _next, last) = (_next, last, last.Next);
        }

        Item? next = _next;
        _next = next?.Next;
        return next?.Value;
    }

    void IValueTaskSource.GetResult(short token) => _comes.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _comes.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) => _comes.OnCompleted(continuation, state, token, flags);
}
