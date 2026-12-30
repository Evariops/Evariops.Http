namespace Evariops.Http.Http3;

/// <summary>
/// What HTTP/3 needs of a connection of QUIC, whatever carries it. Whatever fails for the client's doing, or because the connection is over, does so
/// by an <see cref="IOException"/>; and nobody who waits here goes on inside of a call of another.
/// </summary>
internal interface IQuicConnection
{
    /// <summary>The next stream that the client begins, or null once the connection is over. Asked by one at a time.</summary>
    ValueTask<IQuicStream?> AcceptAsync();

    /// <summary>A stream of the server's own, that it alone writes to. Asked by one at a time.</summary>
    ValueTask<IQuicStream> OpenAsync();

    /// <summary>Ends the connection and all its streams at once.</summary>
    ValueTask CloseAsync(long error);
}

/// <summary>A stream of QUIC. Each side of it is used by one at a time.</summary>
internal interface IQuicStream : IAsyncDisposable
{
    long Id { get; }

    /// <summary>Whether both ends write to it: that is a request. The others are of the end that began them.</summary>
    bool IsBidirectional { get; }

    /// <summary>Whether all that the client sent was read, and it has ended its side. Known at the latest once a read gives 0.</summary>
    bool IsEnded { get; }

    /// <summary>Cancelled once the client reads no more of it or gives up what it was sending, or the stream or its connection is given up here: nobody waits for a response any more.</summary>
    CancellationToken ClientLeft { get; }

    /// <summary>Bytes that came, or 0: the client has ended its side.</summary>
    ValueTask<int> ReadAsync(Memory<byte> into);

    /// <summary>Over once the transport needs the bytes no more.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, bool isLast);

    /// <summary>What still comes is not wanted. A read that waits fails.</summary>
    void AbortRead(long error);

    /// <summary>What was not sent will not be. A write that waits fails.</summary>
    void AbortWrite(long error);
}
