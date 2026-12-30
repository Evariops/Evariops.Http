using System.Buffers;
using System.Numerics;

namespace Evariops.Http.Quic;

/// <summary>
/// Bytes that are sent until the client has said that it has them: each may leave more than once, from wherever it was written from. Pieces are either a copy or the memory
/// of who wrote them, who is told when it is needed no more.
/// </summary>
internal sealed class Outgoing
{
    private readonly record struct Piece(long Start, ReadOnlyMemory<byte> Bytes, byte[]? Copy, Action? IsOver)
    {
        public long End => Start + Bytes.Length;
    }

    private readonly Queue<Piece> _pieces = new();
    private readonly Ranges _acknowledged = new(), _lost = new();

    /// <summary>All that was written, what was sent of it once at least, and what the client has from the first on.</summary>
    public long Written { get; private set; }

    public long Sent { get; private set; }

    public long Acknowledged { get; private set; }

    /// <summary>The memory that the copies take (<see cref="CostOf"/>).</summary>
    public int Copied { get; private set; }

    /// <summary>What a copy of so many bytes takes: arrays of the pool are of a power of 2.</summary>
    public static int CostOf(int bytes) => bytes == 0 ? 0 : (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(bytes, 16, 1 << 30));

    /// <summary>Whether there is anything to send, up to a limit that the client gives for what it has not seen yet.</summary>
    public bool HasToSend(long limit) => _lost.Count > 0 || Sent < Math.Min(Written, limit);

    /// <summary>Adds a copy.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;
        byte[] copy = ArrayPool<byte>.Shared.Rent(bytes.Length);
        bytes.CopyTo(copy);
        _pieces.Enqueue(new Piece(Written, copy.AsMemory(0, bytes.Length), copy, null));
        Written += bytes.Length;
        Copied += CostOf(bytes.Length);
    }

    /// <summary>Adds the bytes from where they are.</summary>
    /// <param name="bytes">The bytes. They stay as they are until <paramref name="isOver"/>.</param>
    /// <param name="isOver">Called once they are needed no more: the client has them, or they will not be sent.</param>
    public void Lend(ReadOnlyMemory<byte> bytes, Action isOver)
    {
        _pieces.Enqueue(new Piece(Written, bytes, null, isOver));
        Written += bytes.Length;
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

    public void CopyTo(long offset, Span<byte> into)
    {
        foreach (Piece piece in _pieces)
        {
            if (piece.End <= offset)
                continue;
            ReadOnlySpan<byte> bytes = piece.Bytes.Span[(int)(offset - piece.Start)..];
            if (bytes.Length >= into.Length)
            {
                bytes[..into.Length].CopyTo(into);
                return;
            }

            bytes.CopyTo(into);
            into = into[bytes.Length..];
            offset = piece.End;
        }
    }

    /// <summary>The client has these.</summary>
    public void Acknowledge(long start, long end)
    {
        _acknowledged.Add(start, end);
        _lost.Remove(start, end); // it was only late
        if (_acknowledged[0].Start > Acknowledged)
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
    }

    private void End(in Piece piece)
    {
        if (piece.Copy is not null)
        {
            ArrayPool<byte>.Shared.Return(piece.Copy);
            Copied -= CostOf(piece.Bytes.Length);
        }

        piece.IsOver?.Invoke();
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
