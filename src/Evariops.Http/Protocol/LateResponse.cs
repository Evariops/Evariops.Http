using Evariops.Http.Buffers;

namespace Evariops.Http.Protocol;

/// <summary>
/// A whole response that a handler has said while somebody else was in the lane of its connection: who is there writes it, behind what was left before. All that it takes serves again, for whatever request of whatever
/// connection is next, but is of one of them until then: it is taken, and left, at once, and given back by who has written it. One whose request is over by then is not written (<see cref="Claim"/>), and is the collector's.
/// </summary>
internal sealed class LateResponse : IServesAgain, IKeepsPiece<LateResponse>
{
    private const int UsualType = 64;

    private static readonly Spare<LateResponse> s_spare = new(static () => new LateResponse(), most: 32, crates: 16);

    private readonly Unsent _body = new();
    private byte[] _type = new byte[UsualType];
    private int _typeLength;
    private ExchangeCore? _of;
    private Turns? _turns;
    private Lane.Piece<LateResponse>? _kept;

    /// <summary>Those of who says it: it is of that request.</summary>
    public Turns Turns => _turns!;

    public ref Lane.Piece<LateResponse>? Kept => ref _kept;

    /// <summary>Leaves a response whose body is the caller's again as soon as this returns.</summary>
    /// <param name="lane">That of the connection.</param>
    /// <param name="of">Who says it, which is told once it may be written (<see cref="ExchangeCore.RespondLate"/>).</param>
    /// <param name="turns">The requests that this serves, one after the other.</param>
    /// <param name="contentType">As it was said, and found right.</param>
    /// <param name="body">All of it.</param>
    public static void Leave(Lane lane, ExchangeCore of, Turns turns, ReadOnlySpan<byte> contentType, ReadOnlySpan<byte> body)
    {
        LateResponse late = Take(of, turns, contentType);
        late._body.Write(body);
        lane.Do(static l => l.Write(), late);
    }

    /// <summary>The same with a body that is given.</summary>
    public static void Leave(Lane lane, ExchangeCore of, Turns turns, ReadOnlySpan<byte> contentType, Unsent body)
    {
        LateResponse late = Take(of, turns, contentType);
        body.MoveTo(late._body);
        lane.Do(static l => l.Write(), late);
    }

    private static LateResponse Take(ExchangeCore of, Turns turns, ReadOnlySpan<byte> contentType)
    {
        LateResponse late = s_spare.Take();
        if (contentType.Length > late._type.Length)
            late._type = new byte[contentType.Length];
        contentType.CopyTo(late._type);
        (late._of, late._turns, late._typeLength) = (of, turns, contentType.Length);
        return late;
    }

    private void Write()
    {
        _of!.RespondLate(_type.AsSpan(0, _typeLength), _body);
        _body.Clear();
        (_of, _turns) = (null, null);
        s_spare.Give(this);
    }
}
