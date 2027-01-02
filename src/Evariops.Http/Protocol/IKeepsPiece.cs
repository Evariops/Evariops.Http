namespace Evariops.Http.Protocol;

/// <summary>What something is left for in a lane with each request: it keeps what that takes, for the next time, and one more is made only when two are left at once.</summary>
/// <typeparam name="T">What it is, itself.</typeparam>
internal interface IKeepsPiece<T> where T : class
{
    /// <summary>For <see cref="Lane"/> alone. Whoever takes it from there has it alone; it is back once the lane has nothing more to do with it.</summary>
    ref Lane.Piece<T>? Kept { get; }
}
