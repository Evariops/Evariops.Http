using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Evariops.Http.Protocol;

/// <summary>
/// What is done to a connection goes by one lane, one piece after the other, whichever threads want it done. Who finds it free is in it until he leaves, and has to do nothing more to touch whatever is of the connection. Who
/// finds somebody there leaves what he has to do, which that one does before he leaves, and goes his way: nobody ever waits for another.
/// </summary>
/// <remarks>
/// Three things hold whoever uses it, and however. Everything is done in the order that it came in: nobody overtakes what was left before, be he on the thread that is in the lane, for he may have seen that it was left and count
/// on it. Nothing is left for an object that serves one request after the other, but for the request that it serves (<see cref="Claim"/>): what comes too late is not done, and never to another. And nobody waits for anything
/// while he has his turn: C# lets no <see cref="Turn"/> be there across an await.
/// </remarks>
/// <param name="leaves">
/// Called in the lane when whoever entered it is about to leave: what was put off until there is nothing else to do. Told whether that is so again, for something was left meanwhile: that is to be short, or others would
/// keep him there for as long as they have something to do.
/// </param>
/// <param name="failed">Who is told of a piece that has failed, for the one that left it is gone. Without, that ends the process, as what fails on a thread of the pool does.</param>
internal sealed class Lane(Action<bool>? leaves = null, Action<Exception>? failed = null)
{
    /// <summary>What somebody has left to do.</summary>
    private sealed class Piece(Action<object?> does, object? of, Claim claim, bool goesOn = false)
    {
        public Piece? Next; // the one that was left before it; and once it was taken, behind it

        /// <summary>Whether it is code that waited for its turn, and has it until it says so; what it does after that is not of it.</summary>
        public bool GoesOn => goesOn;

        public void Do()
        {
            if (claim.Holds)
                does(of);
        }
    }

    private static readonly Piece s_nothing = new(static _ => { }, null, default);

    private Piece? _left;   // the last. Null: nobody is in the lane; and s_nothing, or behind the first: somebody is
    private Piece? _next;   // in the lane: the first of those that were taken from there, and are still to be done
    private int _holder;    // the thread that is in it. Another never sees itself here, whatever it sees
    private bool _isTurn;   // in the lane: whether what runs is somebody's turn. Otherwise it is code that the same thread goes on with before it leaves, which has to have one of its own
    private bool _letsHandlersIn;

    /// <summary>How somebody has his turn, and so what he does at its end.</summary>
    private enum Way : byte
    {
        Same,   // he has it already: what he does is of it, and it ends where it began
        Left,   // he does not, and leaves what he has to do
        Behind, // on the thread that is in the lane, which is not his to leave
        Alone,  // he has entered the lane, and leaves it
    }

    /// <summary>Until it is disposed of, whoever has it may touch whatever is of the connection.</summary>
    public readonly ref struct Turn
    {
        private readonly Lane? _lane;
        private readonly Way _way;

        internal Turn(Lane lane, bool isAlone) => (_lane, _way) = (lane, isAlone ? Way.Alone : Way.Behind);

        public void Dispose()
        {
            if (_way == Way.Alone)
                _lane!.Leave();
            else if (_way == Way.Behind)
                _lane!._isTurn = false;
        }
    }

    /// <summary>Whether the thread that asks is in the lane.</summary>
    public bool IsHere
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _holder == Environment.CurrentManagedThreadId;
    }

    /// <summary>
    /// Takes one's turn. False: another thread is there; or this one is, which goes on with something else, and there is something that was left before. Either way, he may leave there what he has to do. Who has his turn has it
    /// for all that he calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnter(out Turn turn)
    {
        Way way = Enter();
        turn = way >= Way.Behind ? new Turn(this, way == Way.Alone) : default;
        return way != Way.Left;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Way Enter()
    {
        if (!IsHere)
            return TryTake() ? Way.Alone : Way.Left;
        if (_isTurn)
            return Way.Same;
        if (_next is not null || Volatile.Read(ref _left) != s_nothing)
            return Way.Left;
        _isTurn = true;
        return Way.Behind;
    }

    private bool TryTake()
    {
        if (Volatile.Read(ref _left) is not null || Interlocked.CompareExchange(ref _left, s_nothing, null) is not null)
            return false;
        _holder = Environment.CurrentManagedThreadId;
        _isTurn = true;
        return true;
    }

    private void Leave()
    {
        _isTurn = true; // that of what was put off
        for (bool again = false; ; again = true)
        {
            DoLeft();
            leaves?.Invoke(again);
            _holder = 0;
            if (Interlocked.CompareExchange(ref _left, null, s_nothing) == s_nothing)
                return;
            _holder = Environment.CurrentManagedThreadId; // something was left meanwhile
        }
    }

    /// <summary>In the lane. Does what was left until now, in the order that it was: for who is there for long, where nothing is half done.</summary>
    public void DoLeft()
    {
        bool isTurn = _isTurn;
        while (true)
        {
            if (_next is not { } next)
            {
                if (Volatile.Read(ref _left) == s_nothing)
                {
                    _isTurn = isTurn;
                    return;
                }

                for (Piece last = Interlocked.Exchange(ref _left, s_nothing)!; last != s_nothing;)
                    (last.Next, _next, last) = (_next, last, last.Next!);
                continue;
            }

            _next = next.Next;
            Do(next);
        }
    }

    private void Do(Piece piece)
    {
        _isTurn = !piece.GoesOn;
        try
        {
            piece.Do();
        }
        catch (Exception e)
        {
            if (failed is not null)
                failed(e);
            else
                ThreadPool.UnsafeQueueUserWorkItem(static e => ExceptionDispatchInfo.Throw(e), e, preferLocal: false);
        }
    }

    /// <summary>Has something done in the lane: before this returns when nothing is to be done before, and else by who is there.</summary>
    /// <param name="does">What to do. It is static, for nothing to be made when it is done here.</param>
    /// <param name="of">What it is given. If that serves one after the other, it is done for the one that it serves now, or not at all.</param>
    public void Do<T>(Action<T> does, T of) where T : class
    {
        if (TryEnter(out Turn turn))
        {
            using (turn)
                does(of);
            return;
        }

        LeaveTo(new Piece(static all =>
        {
            (Action<T> does, T of) = ((Action<T>, T))all!;
            does(of);
        }, (does, of), new Claim((of as IServesAgain)?.Turns)));
    }

    private void LeaveTo(Piece piece)
    {
        while (true)
        {
            Piece? last = Volatile.Read(ref _left);
            if (last is null)
            {
                if (!TryTake())
                    continue;
                Do(piece); // whoever was there has just left
                Leave();
                return;
            }

            piece.Next = last;
            if (Interlocked.CompareExchange(ref _left, piece, last) == last)
                return;
        }
    }

    // ---- For code that awaits ------------------------------------------------------------------------------------

    /// <summary>
    /// Waits for one's turn: it is there at once, unless there is something to do before, and then whoever is there goes on with the caller once that is done. That thread is still in the lane when the turn is over: a handler is
    /// not to go on so (<see cref="KeepsHandlersOut"/>).
    /// </summary>
    /// <param name="claim">What he has to do there is of this.</param>
    /// <exception cref="ClientGoneException">That is over.</exception>
    public Entry EnterAsync(Claim claim) => new(this, claim);

    /// <inheritdoc cref="EnterAsync"/>
    public struct Entry(Lane lane, Claim claim) : ICriticalNotifyCompletion
    {
        private Way _way;

        public readonly Entry GetAwaiter() => this;

        public bool IsCompleted => (_way = lane.Enter()) != Way.Left;

        public readonly Turn GetResult()
        {
            if (_way == Way.Left)
                lane._isTurn = true; // it has come
            Turn turn = _way == Way.Same ? default : new Turn(lane, _way == Way.Alone);
            if (claim.Holds)
                return turn;
            turn.Dispose();
            throw new ClientGoneException("The request is over.");
        }

        public readonly void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public readonly void UnsafeOnCompleted(Action continuation) =>
            lane.LeaveTo(new Piece(static goesOn => ((Action)goesOn!)(), continuation, default, goesOn: true)); // in any case: he learns there that it is over
    }

    // ---- For handlers --------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the thread that asks is in the lane, and code of an application is not to run there: nobody knows how long that takes, and all that is of the connection would wait for it. A ring lets it in
    /// (<see cref="LetHandlersIn"/>): all that it has waits for that code anyway.
    /// </summary>
    public bool KeepsHandlersOut => IsHere && !_letsHandlersIn;

    /// <summary>In the lane: says whether handlers may run there from now on, each of which takes its own turn. Gives what was said before, to be said again.</summary>
    public bool LetHandlersIn(bool lets)
    {
        bool before = _letsHandlersIn;
        (_letsHandlersIn, _isTurn) = (lets, !lets);
        return before;
    }

    /// <summary>
    /// Over where a handler may go on: here, or else on a thread of the pool. That is not by a task that another thread ends: it may have by the time that it is looked at, and who sees that goes on here.
    /// </summary>
    public Exit OutAsync() => new(this);

    /// <inheritdoc cref="OutAsync"/>
    public readonly struct Exit(Lane lane) : ICriticalNotifyCompletion
    {
        public Exit GetAwaiter() => this;

        public bool IsCompleted => !lane.KeepsHandlersOut;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public void UnsafeOnCompleted(Action continuation) => ThreadPool.UnsafeQueueUserWorkItem(static goesOn => goesOn(), continuation, preferLocal: false);
    }
}
