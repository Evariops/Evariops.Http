using System.IO.Pipelines;

namespace Evariops.Http.Buffers;

/// <summary>What sends bytes from where they are, in as many pieces as they lie in, rather than through memory of its own.</summary>
internal interface ITakesPieces
{
    /// <summary>From how many bytes on, all together, it copies none of them.</summary>
    int Worth { get; }

    /// <summary>The most bytes that it sends as one. What is cut to that beforehand is not cut again.</summary>
    int AtOnce { get; }

    /// <summary>
    /// Sends what was written, then the pieces, one behind the other. It is a flush. They are left alone until it ends, and it does not end as long as anybody may read them, whatever becomes of the connection.
    /// </summary>
    ValueTask<FlushResult> SendAsync(ReadOnlySpan<ReadOnlyMemory<byte>> pieces);

    /// <summary>The same for what is in a buffer of the server's own.</summary>
    ValueTask<FlushResult> SendAsync(PooledBuffer bytes);
}
