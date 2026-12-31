using System.Buffers;
using System.IO.Pipelines;
using Evariops.Http.Buffers;

namespace Evariops.Http.Http2;

/// <summary>
/// What a connection has to send: its frames, but for the larger bodies, which stay where they are and leave from there, each behind the head of its frame. A connection has two of these: one is
/// written while the other leaves.
/// </summary>
internal sealed class Outbox
{
    /// <summary>From so many bytes on, a body stays where it is. The kernel takes one piece more slower than fewer than that are copied.</summary>
    public const int WorthShowing = 4 * 1024;

    private readonly PooledBuffer _frames = new();
    private readonly List<(int At, ReadOnlyMemory<byte> Bytes)> _shown = []; // bodies, and how much of the frames is before each
    private readonly List<byte[]> _arrays = []; // of the pool: something here lies in them, or in what leaves, and nobody else needs them
    private ReadOnlyMemory<byte>[] _pieces = [];
    private long _ofBodies;
    private long _rests; // what else those arrays hold, that will never leave

    /// <summary>The bytes to send.</summary>
    public long Length => _frames.Length + _ofBodies;

    /// <summary>Those that are in memory of the server.</summary>
    public long Held { get; private set; }

    /// <summary>Whether it has arrays to give back.</summary>
    public bool IsHolding => _arrays.Count > 0;

    /// <summary>For the bytes of a frame, which are written here.</summary>
    public Span<byte> GetSpan(int size) => _frames.GetSpan(size);

    public void Advance(int count)
    {
        _frames.Advance(count);
        Held += count;
    }

    /// <summary>A body, that leaves from where it is, behind what was written. It stays as it is until <see cref="HasLeft"/>.</summary>
    public void Show(ReadOnlyMemory<byte> body, bool isHeld)
    {
        _shown.Add((_frames.Length, body));
        _ofBodies += body.Length;
        if (isHeld)
            Held += body.Length;
    }

    /// <summary>An array of the pool that a stream needs no more, once what was shown of it has left. So many bytes of it never will.</summary>
    public void Keep(byte[] array, int rest)
    {
        _arrays.Add(array);
        _rests += rest;
    }

    /// <summary>Sends all of it. Nothing here is touched before that is over, and then <see cref="HasLeft"/> is called.</summary>
    public ValueTask<FlushResult> SendAsync(PipeWriter output, ITakesPieces? taker)
    {
        if (taker is null)
        {
            int from = 0;
            foreach ((int at, ReadOnlyMemory<byte> body) in _shown)
            {
                output.Write(_frames.Written[from..at]);
                output.Write(body.Span);
                from = at;
            }

            output.Write(_frames.Written[from..]);
            return output.FlushAsync();
        }

        ReadOnlyMemory<byte> frames = _frames.WrittenMemory;
        if (_shown.Count == 0)
            return taker.SendAsync(new ReadOnlySpan<ReadOnlyMemory<byte>>(in frames));
        if (_pieces.Length <= 2 * _shown.Count)
            _pieces = new ReadOnlyMemory<byte>[2 * _shown.Count + 1];
        int count = 0, before = 0;
        foreach ((int at, ReadOnlyMemory<byte> body) in _shown)
        {
            _pieces[count++] = frames[before..at];
            _pieces[count++] = body;
            before = at;
        }

        if (before < frames.Length)
            _pieces[count++] = frames[before..];
        return taker.SendAsync(_pieces.AsSpan(0, count));
    }

    /// <summary>Nobody reads any of it any more: its memory serves others. Gives how many bytes of the arrays had not left.</summary>
    public long HasLeft()
    {
        _frames.Release();
        if (_shown.Count > 0)
        {
            _shown.Clear();
            Array.Clear(_pieces); // which would have the memory of others live on
        }

        foreach (byte[] array in _arrays)
            ArrayPool<byte>.Shared.Return(array);
        _arrays.Clear();
        long rests = _rests;
        _ofBodies = Held = _rests = 0;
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
