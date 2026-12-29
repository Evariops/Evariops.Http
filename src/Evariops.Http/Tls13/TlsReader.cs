namespace Evariops.Http.Tls13;

/// <summary>Numbers and vectors, one after the other (RFC 9846, 3). What is shorter than it says, or longer, is no message.</summary>
internal ref struct TlsReader(ReadOnlySpan<byte> bytes)
{
    private ReadOnlySpan<byte> _rest = bytes;

    public readonly int Left => _rest.Length;

    public readonly bool IsAtEnd => _rest.IsEmpty;

    public ReadOnlySpan<byte> Take(int length)
    {
        if (length > _rest.Length)
            throw Wrong();
        ReadOnlySpan<byte> taken = _rest[..length];
        _rest = _rest[length..];
        return taken;
    }

    public int Byte() => Take(1)[0];

    public int Short()
    {
        ReadOnlySpan<byte> two = Take(2);
        return (two[0] << 8) | two[1];
    }

    /// <summary>A vector whose length is of one byte. It has so many bytes at least, and counts items of so many.</summary>
    public ReadOnlySpan<byte> ShortVector(int least, int item = 1) => Vector(Byte(), least, item);

    /// <summary>The same, whose length is of two bytes.</summary>
    public ReadOnlySpan<byte> Vector(int least, int item = 1) => Vector(Short(), least, item);

    private ReadOnlySpan<byte> Vector(int length, int least, int item) => length >= least && length % item == 0 ? Take(length) : throw Wrong();

    public readonly void End()
    {
        if (!_rest.IsEmpty)
            throw Wrong();
    }

    private static TlsException Wrong() => new(TlsAlert.DecodeError, "A message is not of the length that it says.");
}
