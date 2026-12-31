using System.Buffers;

namespace Evariops.Http.Buffers;

/// <summary>A piece of a body, as whoever writes it has it: bytes that are the writer's again at once, and are copied; or an array of the pool, that is given away with what lies in it.</summary>
internal readonly ref struct BodyPiece
{
    private readonly ReadOnlySpan<byte> _one;
    private readonly ReadOnlySequence<byte> _several;

    public BodyPiece(ReadOnlySpan<byte> bytes)
    {
        _one = bytes;
        Length = bytes.Length;
    }

    public BodyPiece(ReadOnlySequence<byte> bytes)
    {
        Length = bytes.Length;
        if (bytes.IsSingleSegment)
            _one = bytes.FirstSpan;
        else
            _several = bytes;
    }

    /// <param name="bytes">The bytes, that nobody changes any more.</param>
    /// <param name="array">What they lie in, that is of the pool: whoever writes the piece gives it back, whatever happens.</param>
    public BodyPiece(ReadOnlyMemory<byte> bytes, byte[] array)
    {
        _one = bytes.Span;
        (Given, Array, Length) = (bytes, array, bytes.Length);
    }

    public long Length { get; }

    /// <summary>The same as they are to leave, and the array to give back, when there is one.</summary>
    public ReadOnlyMemory<byte> Given { get; }

    public byte[]? Array { get; }

    /// <summary>Puts it behind what waits. An array is that one's from here on.</summary>
    public void AddTo(Unsent unsent)
    {
        if (Array is not null)
            unsent.Show(Given, Array);
        else if (_one.IsEmpty)
            unsent.Write(_several);
        else
            unsent.Write(_one);
    }

    /// <summary>Nothing of it is needed any more.</summary>
    public void GiveBack() => Unsent.GiveBack(Array);

    public Enumerator GetEnumerator() => new(_one, _several);

    /// <summary>The spans that it lies in.</summary>
    public ref struct Enumerator(ReadOnlySpan<byte> one, ReadOnlySequence<byte> several)
    {
        private readonly ReadOnlySpan<byte> _one = one;
        private ReadOnlySequence<byte>.Enumerator _several = several.GetEnumerator();
        private bool _isBegun;

        public ReadOnlySpan<byte> Current { get; private set; }

        public bool MoveNext()
        {
            if (!_isBegun && !_one.IsEmpty)
            {
                Current = _one;
                return _isBegun = true;
            }

            _isBegun = true;
            if (!_one.IsEmpty || !_several.MoveNext())
                return false;
            Current = _several.Current.Span;
            return true;
        }
    }
}
