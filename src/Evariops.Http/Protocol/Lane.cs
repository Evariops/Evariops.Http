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
/// <param name="mostForOthers">How many pieces somebody who leaves does for others, at the most: a thread that has nothing else to do goes on with the rest. For a lane that many have in common, who leave something without end.</param>
internal sealed class Lane(Action<bool>? leaves = null, Action<Exception>? failed = null, int mostForOthers = int.MaxValue)
{
    private Action<bool>? _leaves = leaves;
    private Action<Exception>? _failed = failed;

    /// <summary>For who finds the lane of what is below him, and is the one who has something to do there: before anybody else enters it.</summary>
    public void Tell(Action<bool> leaves, Action<Exception> failed) => (_leaves, _failed) = (leaves, failed);

    /// <summary>What becomes of what was left.</summary>
    public enum Kind : byte
    {
        Does,    // it is done, and that is all
        GoesOn,  // it is code that waited for its turn, and has it until it says so: what it does after that is not of it
        ComesIn, // it is code that wants the lane for itself, and is given it once all that was left is done: it goes on by a thread that has nothing else to do there
    }

    /// <summary>What somebody has left to do. It is the lane's from then on, and nobody else's until it is done.</summary>
    public abstract class Piece
    {
        public Piece? Next; // the one that was left before it; and once it was taken, behind it

        public Kind Kind { get; protected set; }

        public abstract void Do();
    }

    /// <summary>Something to do with an object.</summary>
    public sealed class Piece<T> : Piece where T : class
    {
        private Action<T>? _does;
        private T? _of;
        private Claim _claim;

        /// <summary>One for this: that which the object has kept, if it keeps any and it is there.</summary>
        public static Piece<T> To(Action<T> does, T of)
        {
            Piece<T> piece = (of is IKeepsPiece<T> keeps ? Interlocked.Exchange(ref keeps.Kept, null) : null) ?? new Piece<T>();
            (piece._does, piece._of, piece._claim) = (does, of, new Claim((of as IServesAgain)?.Turns));
            return piece;
        }

        public override void Do()
        {
            (Action<T> does, T of, Claim claim) = (_does!, _of!, _claim);
            (_does, _of, _claim) = (null, null, default);
            if (of is IKeepsPiece<T> keeps)
                Volatile.Write(ref keeps.Kept, this); // the lane has let it go: it may be left again while this is done, for the same object
            if (claim.Holds)
                does(of);
        }
    }

    /// <summary>Code that waits for its turn. The lane keeps one, for the next that does.</summary>
    private sealed class Waiting(Lane lane) : Piece
    {
        private Action? _goesOn;

        public static Waiting In(Lane lane, Action goesOn, Kind kind)
        {
            Waiting waiting = Interlocked.Exchange(ref lane._waiting, null) ?? new Waiting(lane);
            (waiting._goesOn, waiting.Kind) = (goesOn, kind);
            return waiting;
        }

        public override void Do()
        {
            Action goesOn = _goesOn!;
            _goesOn = null;
            Volatile.Write(ref lane._waiting, this);
            goesOn(); // in any case: he learns there whether what he waited with is over
        }
    }

    private sealed class Nothing : Piece
    {
        public override void Do()
        {
        }
    }

    private static readonly Nothing s_nothing = new();

    private Piece? _left;   // the last. Null: nobody is in the lane; and s_nothing, or behind the first: somebody is
    private Piece? _next;   // in the lane: the first of those that were taken from there, and are still to be done
    private Piece? _coming; // in the lane: the first of those who want it for themselves. They are beside the others: whoever is there still does what is left behind them, and may count on that
    private int _holder;    // the thread that is in it. Another never sees itself here, whatever it sees
    private bool _isTurn;   // in the lane: whether what runs is somebody's turn. Otherwise it is code that the same thread goes on with before it leaves, which has to have one of its own
    private bool _letsHandlersIn;
    private Waiting? _waiting; // that serves again: whoever takes it from there has it alone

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
        if (HasLeft)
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
            if (!DoLeft(mostForOthers))
            {
                (_holder, _isTurn) = (0, false);
                ThreadPool.UnsafeQueueUserWorkItem(static lane => lane.GoOn(), this, preferLocal: false); // it is in the lane from here on: nobody finds it free
                return;
            }

            SeeToTheRest(again);
            if (_coming is { } other)
            {
                _coming = other.Next;
                (_holder, _isTurn) = (0, false);
                ThreadPool.UnsafeQueueUserWorkItem(static p => p.Do(), other, preferLocal: false); // it has the lane from here on: nobody finds it free
                return;
            }

            _holder = 0;
            if (Interlocked.CompareExchange(ref _left, null, s_nothing) == s_nothing)
                return;
            _holder = Environment.CurrentManagedThreadId; // something was left meanwhile
        }
    }

    private void GoOn()
    {
        _holder = Environment.CurrentManagedThreadId;
        Leave();
    }

    /// <summary>However that ends, the lane is left: it would be nobody's otherwise, and for ever.</summary>
    private void SeeToTheRest(bool again)
    {
        try
        {
            _leaves?.Invoke(again);
        }
        catch (Exception e)
        {
            Tell(e);
        }
    }

    private void Tell(Exception e)
    {
        if (_failed is not null)
            _failed(e);
        else
            ThreadPool.UnsafeQueueUserWorkItem(static e => ExceptionDispatchInfo.Throw(e), e, preferLocal: false);
    }

    /// <summary>In the lane: whether there is something that was left, and is not done yet.</summary>
    public bool HasLeft
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _next is not null || Volatile.Read(ref _left) != s_nothing;
    }

    /// <summary>
    /// In the lane. Does what was left until now, in the order that it was, all of it: for who is there for long, where nothing is half done. Who wants the lane for himself has it once this one has left.
    /// </summary>
    public void DoLeft() => DoLeft(int.MaxValue);

    /// <summary>The same, and so many pieces at the most. False: there is more.</summary>
    private bool DoLeft(int most)
    {
        bool isTurn = _isTurn;
        while (true)
        {
            if (_next is not { } next)
            {
                if (Volatile.Read(ref _left) == s_nothing)
                {
                    _isTurn = isTurn;
                    return true;
                }

                for (Piece last = Interlocked.Exchange(ref _left, s_nothing)!; last != s_nothing;)
                    (last.Next, _next, last) = (_next, last, last.Next!);
                continue;
            }

            if (most-- == 0)
            {
                _isTurn = isTurn;
                return false;
            }

            (_next, next.Next) = (next.Next, null);
            if (next.Kind == Kind.ComesIn)
                IsToCome(next);
            else
                Do(next);
        }
    }

    private void IsToCome(Piece piece)
    {
        ref Piece? last = ref _coming;
        while (last is not null)
            last = ref last.Next;
        last = piece;
    }

    private void Do(Piece piece)
    {
        _isTurn = piece.Kind == Kind.Does;
        try
        {
            piece.Do();
        }
        catch (Exception e)
        {
            Tell(e);
        }
    }

    /// <summary>
    /// Has something done in the lane: before this returns when nothing is to be done before, and else by who is there. What is left again and again for the same object is left with what that keeps
    /// (<see cref="IKeepsPiece{T}"/>).
    /// </summary>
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

        LeaveTo(Piece<T>.To(does, of));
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
                if (piece.Kind == Kind.ComesIn)
                {
                    piece.Do(); // he leaves it himself
                    return;
                }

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

    /// <summary>
    /// Waits for the lane itself: for who is there for long, or runs code of others, which is not to be done by a thread that only passes by. When somebody else is there, who leaves it to him, he goes on by a thread of the
    /// pool; and not in the lane, or he would already have his turn there.
    /// </summary>
    public Entry ComeInAsync() => new(this, Claim.OfConnection, comesIn: true);

    /// <inheritdoc cref="EnterAsync"/>
    public struct Entry(Lane lane, Claim claim, bool comesIn = false) : ICriticalNotifyCompletion
    {
        private Way _way;

        public readonly Entry GetAwaiter() => this;

        public bool IsCompleted => (_way = lane.Enter()) != Way.Left;

        public readonly Turn GetResult()
        {
            Way way = _way;
            if (way == Way.Left)
            {
                lane._isTurn = true; // it has come
                if (comesIn)
                    (lane._holder, way) = (Environment.CurrentManagedThreadId, Way.Alone);
            }

            Turn turn = way == Way.Same ? default : new Turn(lane, way == Way.Alone);
            if (claim.Holds)
                return turn;
            turn.Dispose();
            throw new ClientGoneException("The request is over.");
        }

        public readonly void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

        public readonly void UnsafeOnCompleted(Action continuation) =>
            lane.LeaveTo(Waiting.In(lane, continuation, comesIn ? Kind.ComesIn : Kind.GoesOn));
    }

    // ---- For handlers --------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the thread that asks is in the lane, and code of an application is not to run there: nobody knows how long that takes, and all that is of the connection would wait for it. A ring lets it in
    /// (<see cref="LetHandlersIn"/>): all that it has waits for that code anyway.
    /// </summary>
    public bool KeepsHandlersOut => IsHere && !_letsHandlersIn;

    /// <summary>In the lane: lets handlers run there until what this gives is disposed of, each of which takes its own turn.</summary>
    public Guests LetHandlersIn()
    {
        var guests = new Guests(this, _letsHandlersIn, _isTurn);
        (_letsHandlersIn, _isTurn) = (true, false);
        return guests;
    }

    /// <inheritdoc cref="LetHandlersIn"/>
    public readonly ref struct Guests(Lane lane, bool letThemIn, bool wasTurn)
    {
        public void Dispose() => (lane._letsHandlersIn, lane._isTurn) = (letThemIn, wasTurn);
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
