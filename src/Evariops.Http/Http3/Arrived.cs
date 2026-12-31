using Evariops.Http.Buffers;

namespace Evariops.Http.Http3;

/// <summary>What came of a stream and was not used yet. It is read where QUIC has put it together, but for the beginning of something that is cut, which is copied before the rest of it.</summary>
internal sealed class Arrived
{
    private readonly PooledBuffer _joined = new();
    private ReadOnlyMemory<byte> _rest; // there, or in the last piece

    public int Length => _rest.Length;

    public ReadOnlySpan<byte> Span => _rest.Span;

    /// <summary>The same, which is there until <see cref="Keep"/> is called.</summary>
    public ReadOnlyMemory<byte> Memory => _rest;

    /// <summary>The first bytes were used.</summary>
    public void Consume(int count) => _rest = _rest[count..];

    /// <summary>The last piece is about to be another's: what is left of it is kept here.</summary>
    public void Keep()
    {
        if (_joined.Length > 0)
            _joined.Consume(_joined.Length - _rest.Length);
        else if (!_rest.IsEmpty)
            _joined.Write(_rest.Span);
        _rest = _joined.WrittenMemory;
    }

    /// <summary>A piece that came behind what was kept.</summary>
    public void Add(ReadOnlyMemory<byte> piece)
    {
        if (_joined.Length == 0)
        {
            _rest = piece;
            return;
        }

        _joined.Write(piece.Span);
        _rest = _joined.WrittenMemory;
    }

    public void Release()
    {
        _rest = default;
        _joined.Release();
    }
}
