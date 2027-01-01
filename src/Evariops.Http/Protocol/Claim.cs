namespace Evariops.Http.Protocol;

/// <summary>What serves one after the other: a stream object, that is of another request once its own is over.</summary>
internal interface IServesAgain
{
    Turns Turns { get; }
}

/// <summary>
/// Which of those that it serves such an object is at. It goes to the next as one ends, and as another begins: in the lane of its connection, where nobody else is at that moment. Of its own, for a <see cref="Claim"/> to look
/// at it without asking what the object is.
/// </summary>
internal sealed class Turns
{
    public int Now { get; private set; }

    public void Next() => Now++;
}

/// <summary>
/// That somebody has to do with what such an object serves now, and not with what it serves next. Whoever goes on with the object later than now has one from before he waited: there is no way into the lane without
/// (<see cref="Lane.EnterAsync"/>), and what is left there has one of its own (<see cref="Lane.Do{T}"/>). Who comes too late finds so that it is over, and nothing of his reaches the next.
/// </summary>
internal readonly struct Claim(Turns? of)
{
    private readonly int _turn = of?.Now ?? 0;

    /// <summary>For what is of the connection itself, which is never another.</summary>
    public static Claim OfConnection => default;

    /// <summary>In the lane, where that cannot change: whether the object serves the same still.</summary>
    public bool Holds => of is null || of.Now == _turn;
}
