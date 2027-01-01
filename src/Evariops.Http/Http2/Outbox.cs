using System.Buffers;
using System.IO.Pipelines;
using Evariops.Http.Buffers;

namespace Evariops.Http.Http2;

/// <summary>
/// What a connection has to send: its frames, but for the larger bodies, which stay where they are and leave from there, each behind the head of its frame. A connection has two of these: one is
/// written while the other leaves.
/// </summary>
/// <param name="isReadLater">Whether what sends it reads it where it is, in as many pieces as there are (<see cref="ITakesPieces.ReadsLater"/>): what is written is not gathered in one then.</param>
internal sealed class Outbox(bool isReadLater) : IKeepsArrays
{
    private const int WorthLeaving = 16 * 1024, MostOfArray = 64 * 1024;

    private readonly PooledBuffer _frames = new();
    private ReadOnlyMemory<byte>[] _pieces = []; // what there is, in its order, but for the last of the frames
    private int _count, _inPieces;               // of the frames that are here, those that have their piece already
    private long _ofPieces;
    private readonly List<byte[]> _arrays = [];  // of the pool: something here lies in them, or in what leaves, and nobody else needs them
    private long _rests; // what else those arrays hold, that will never leave

    /// <summary>The bytes to send.</summary>
    public long Length => _ofPieces + _frames.Length - _inPieces;

    /// <summary>Those that are in memory of the server.</summary>
    public long Held { get; private set; }

    /// <summary>Whether it has arrays to give back.</summary>
    public bool IsHolding => _arrays.Count > 0;

    /// <summary>For the bytes of a frame, which are written here.</summary>
    public Span<byte> GetSpan(int size)
    {
        if (_frames.Free < size && _frames.Length > 0)
            MakeRoom(size);
        return _frames.GetSpan(size);
    }

    /// <summary>What is written stays where it is once there is much of it, and what comes next goes to another array: nothing is copied for there to be more.</summary>
    private void MakeRoom(int size)
    {
        if (_count == 0 && (!isReadLater || _frames.Length < WorthLeaving))
            return; // it grows
        int next = Math.Min(_frames.Capacity * 2, MostOfArray);
        ShowFrames();
        _frames.Take(out byte[] array);
        _inPieces = 0;
        _arrays.Add(array);
        _frames.GetSpan(Math.Max(size, next));
    }

    public void Advance(int count)
    {
        _frames.Advance(count);
        Held += count;
    }

    /// <summary>A body, that leaves from where it is, behind what was written. It stays as it is until <see cref="HasLeft"/>.</summary>
    public void Show(ReadOnlyMemory<byte> body, bool isHeld)
    {
        ShowFrames();
        Add(body);
        if (isHeld)
            Held += body.Length;
    }

    private void ShowFrames()
    {
        if (_frames.Length == _inPieces)
            return;
        Add(_frames.WrittenMemory[_inPieces..]);
        _inPieces = _frames.Length;
    }

    private void Add(ReadOnlyMemory<byte> piece)
    {
        if (_count == _pieces.Length)
            Array.Resize(ref _pieces, Math.Max(8, _count * 2));
        _pieces[_count++] = piece;
        _ofPieces += piece.Length;
    }

    /// <summary>An array of the pool that a stream needs no more, once what was shown of it has left. So many bytes of it never will.</summary>
    public void Keep(byte[] array, int rest)
    {
        _arrays.Add(array);
        _rests += rest;
    }

    /// <summary>Sends all of it. Nothing here is touched before that is over, and then <see cref="HasLeft"/> is called.</summary>
    /// <param name="output">Where to.</param>
    /// <param name="taker">What sends from here the bytes that go there, if they are worth it.</param>
    public ValueTask<FlushResult> SendAsync(PipeWriter output, ITakesPieces? taker)
    {
        if (taker is null || Length < taker.Worth)
        {
            foreach (ReadOnlyMemory<byte> piece in _pieces.AsSpan(0, _count))
                output.Write(piece.Span);
            output.Write(_frames.Written[_inPieces..]);
            return output.FlushAsync();
        }

        if (_count == 0)
            return taker.SendAsync(_frames);
        ShowFrames();
        return taker.SendAsync(_pieces.AsSpan(0, _count));
    }

    /// <summary>Nobody reads any of it any more: its memory serves others. Gives how many bytes of the arrays had not left.</summary>
    public long HasLeft()
    {
        _frames.Release();
        if (_count > 0)
            Array.Clear(_pieces, 0, _count); // which would have the memory of others live on
        foreach (byte[] array in _arrays)
            ArrayPool<byte>.Shared.Return(array);
        _arrays.Clear();
        long rests = _rests;
        _ofPieces = Held = _rests = _count = _inPieces = 0;
        return rests;
    }

    /// <summary>The connection is over, and this never leaves. Arrays that something lies in which <paramref name="leaving"/> has are given back with it.</summary>
    public void GiveUp(Outbox? leaving)
    {
        if (leaving is not null)
        {
            leaving._arrays.AddRange(_arrays);
            _arrays.Clear();
        }

        HasLeft();
    }
}
