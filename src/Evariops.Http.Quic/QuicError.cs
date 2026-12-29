namespace Evariops.Http.Quic;

/// <summary>Why a connection ends, as the client is told (RFC 9000, 20.1).</summary>
internal enum QuicError
{
    ProtocolViolation = 0x0A,
    KeyUpdate = 0x0E,
    AeadLimitReached = 0x0F,
}

/// <summary>What ends the connection of a client that breaks the protocol. A packet that is not known to be its own never does: it is dropped.</summary>
internal sealed class QuicException(QuicError error, string reason) : Exception(reason)
{
    public QuicError Error { get; } = error;
}
