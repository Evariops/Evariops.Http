using System.Buffers;
using System.Numerics;
using Evariops.Http.Buffers;

namespace Evariops.Http.Quic;

/// <summary>
/// Bytes that are sent until the client has said that it has them: each may leave more than once, from where it lies. That is an array of the pool, which goes back there then, or memory that stays as it is.
/// </summary>
internal sealed class Outgoing(ArrayPool<byte>? pool = null)
{
    private readonly record struct Piece(long Start, ReadOnlyMemory<byte> Bytes, byte[]? Array, int Cost)
    {
        public long End => Start + Bytes.Length;
    }

    private readonly ArrayPool<byte> _pool = pool ?? Arrays.Shared;
    private readonly Queue<Piece> _pieces = new();
    private readonly Ranges _acknowledged = new(), _lost = new();

    /// <summary>All that was written, what was sent of it once at least, and what the client has from the first on.</summary>
    public long Written { get; private set; }

    public long Sent { get; private set; }

    public long Acknowledged { get; private set; }

    /// <summary>The memory that the arrays take, those that count.</summary>
    public int Cost { get; private set; }

    /// <summary>What a copy of so many bytes takes: arrays of the pool are of a power of 2.</summary>
    public static int CostOf(int bytes) => bytes == 0 ? 0 : (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(bytes, 16, 1 << 30));

    /// <summary>It is for other bytes from now on, of which none was written.</summary>
    public void Begin()
    {
        Release();
        _acknowledged.Clear();
        Written = Sent = Acknowledged = 0;
    }

    /// <summary>Whether it had much at once to remember, and has the memory for it still.</summary>
    public bool WasLong { get; private set; }

    /// <summary>Whether there is anything to send, up to a limit that the client gives for what it has not seen yet.</summary>
    public bool HasToSend(long limit) => _lost.Count > 0 || Sent < Math.Min(Written, limit);

    /// <summary>Adds a copy.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;
        byte[] copy = _pool.Rent(bytes.Length);
        bytes.CopyTo(copy);
        Add(copy.AsMemory(0, bytes.Length), copy, CostOf(bytes.Length));
    }

    /// <summary>Adds the bytes from where they are, which nobody changes any more.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <param name="array">What they lie in, when that is of the pool: it goes back there once the client has them, or they will not be sent.</param>
    /// <param name="cost">What that counts for (<see cref="Cost"/>).</param>
    public void Add(ReadOnlyMemory<byte> bytes, byte[]? array, int cost)
    {
        _pieces.Enqueue(new Piece(Written, bytes, array, cost));
        WasLong |= _pieces.Count > 2 * Ranges.Many;
        Written += bytes.Length;
        Cost += cost;
    }

    /// <summary>The next to send: what was lost first, else what was never sent, as many as there is room for. Gives where they begin and how many they are.</summary>
    public (long Offset, int Length) Next(int room, long limit)
    {
        if (_lost.Count > 0)
        {
            (long start, long end) = _lost[0];
            int again = (int)Math.Min(room, end - start);
            _lost.RemoveFirst(again);
            return (start, again);
        }

        int length = (int)Math.Min(room, Math.Min(Written, limit) - Sent);
        Sent += length;
        return (Sent - length, length);
    }

    /// <summary>Writes so many of them, from there on. When it does not hold them all, the packet does not leave: it has told already how many follow.</summary>
    public void WriteTo(ref FrameWriter writer, long offset, int length)
    {
        foreach (Piece piece in _pieces)
        {
            if (length == 0)
                return;
            if (piece.End <= offset)
                continue;
            if (piece.Start > offset)
                break;
            ReadOnlySpan<byte> bytes = piece.Bytes.Span[(int)(offset - piece.Start)..];
            bytes = bytes[..Math.Min(length, bytes.Length)];
            writer.Bytes(bytes);
            (offset, length) = (offset + bytes.Length, length - bytes.Length);
        }

        if (length > 0)
            throw new InvalidOperationException("The bytes to send are not held any more.");
    }

    /// <summary>The client has these.</summary>
    public void Acknowledge(long start, long end)
    {
        _acknowledged.Add(start, end);
        _lost.Remove(start, end); // it was only late
        WasLong |= _acknowledged.Count > Ranges.Many || _lost.Count > Ranges.Many;
        if (_acknowledged.Count == 0 || _acknowledged[0].Start > Acknowledged) // what ends the stream alone has no bytes
            return;
        Acknowledged = _acknowledged[0].End;
        while (_pieces.TryPeek(out Piece first) && first.End <= Acknowledged)
            End(_pieces.Dequeue());
    }

    /// <summary>These did not come: they are sent again, but for what the client has by another packet.</summary>
    public void Lose(long start, long end)
    {
        for (int i = 0; i < _acknowledged.Count && start < end; i++)
        {
            (long first, long behind) = _acknowledged[i];
            if (behind <= start)
                continue;
            if (first >= end)
                break;
            _lost.Add(start, Math.Min(first, end));
            start = Math.Max(start, behind);
        }

        _lost.Add(start, end);
        WasLong |= _lost.Count > Ranges.Many;
    }

    private void End(in Piece piece)
    {
        Cost -= piece.Cost;
        if (piece.Array is not null)
            _pool.Return(piece.Array);
    }

    /// <summary>Nothing more of it is sent.</summary>
    public void Release()
    {
        while (_pieces.TryDequeue(out Piece piece))
            End(piece);
        _lost.Clear();
        Written = Sent;
    }
}
