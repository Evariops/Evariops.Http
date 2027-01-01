using Evariops.Http.Protocol;

namespace Evariops.Http.Http3;

/// <summary>
/// What HTTP/3 needs of a connection of QUIC, whatever carries it. Whatever fails for the client's doing, or because the connection is over, does so
/// by an <see cref="IOException"/>; and nobody who waits here goes on inside of a call of another.
/// </summary>
internal interface IQuicConnection
{
    /// <summary>Who does something with the connection or with one of its streams is in there, but where it is said that any thread may.</summary>
    Lane Lane { get; }

    /// <summary>The next stream that the client begins, or null once the connection is over. Asked by one at a time, on any thread.</summary>
    ValueTask<IQuicStream?> AcceptAsync();

    /// <summary>A stream of the server's own, that it alone writes to. Asked by one at a time, on any thread.</summary>
    ValueTask<IQuicStream> OpenAsync();

    /// <summary>Ends the connection and all its streams at once. Any thread.</summary>
    void Close(long error);
}

/// <summary>What is written to a stream.</summary>
/// <param name="Bytes">The bytes, that nobody changes any more.</param>
/// <param name="Array">What they lie in, when that is of the pool: it is the stream's to give back, whatever becomes of it.</param>
/// <param name="IsLast">Whether the stream ends behind them.</param>
/// <param name="IsFollowed">Whether others come at once: there is no hurry for these to leave.</param>
internal readonly record struct QuicPiece(ReadOnlyMemory<byte> Bytes, byte[]? Array = null, bool IsLast = false, bool IsFollowed = false);

/// <summary>A stream of QUIC. Each side of it is used by one at a time.</summary>
internal interface IQuicStream : IAsyncDisposable
{
    long Id { get; }

    /// <summary>Whether both ends write to it: that is a request. The others are of the end that began them.</summary>
    bool IsBidirectional { get; }

    /// <summary>Whether all that the client sent was read, and it has ended its side. Known at the latest once a read gives nothing.</summary>
    bool IsEnded { get; }

    /// <summary>Cancelled once the client reads no more of it or gives up what it was sending, or the stream or its connection is given up here: nobody waits for a response any more.</summary>
    CancellationToken ClientLeft { get; }

    /// <summary>
    /// Any thread. The next bytes that came, as many as there are, or none: the client has ended its side. They stay there until the next read, or until the stream is disposed: the client may send as many more only then.
    /// </summary>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync();

    /// <summary>Over once there is room for more. The bytes stay as they are, though this is over, for as long as the client may miss them.</summary>
    ValueTask WriteAsync(in QuicPiece piece);

    /// <summary>Whoever served it, and has disposed of it, knows nothing of it any more, and calls nothing of it: it may serve another request.</summary>
    void Leave();

    /// <summary>What still comes is not wanted. A read that waits fails.</summary>
    void AbortRead(long error);

    /// <summary>What was not sent will not be. A write that waits fails.</summary>
    void AbortWrite(long error);
}
