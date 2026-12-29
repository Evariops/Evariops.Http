namespace Evariops.Http.Quic;

/// <summary>Why a connection ends, as the client is told (RFC 9000, 20.1). An alert of TLS is one too, from <see cref="Crypto"/> on (RFC 9001, 4.8).</summary>
internal enum QuicError
{
    None = 0x00,
    Internal = 0x01,
    Refused = 0x02,
    FlowControl = 0x03,
    StreamLimit = 0x04,
    StreamState = 0x05,
    FinalSize = 0x06,
    FrameEncoding = 0x07,
    TransportParameter = 0x08,
    ConnectionIdLimit = 0x09,
    ProtocolViolation = 0x0A,
    Application = 0x0C,
    CryptoBufferExceeded = 0x0D,
    KeyUpdate = 0x0E,
    AeadLimitReached = 0x0F,
    Crypto = 0x100,
}

/// <summary>What ends the connection of a client that breaks the protocol. A packet that is not known to be its own never does: it is dropped.</summary>
internal sealed class QuicException(QuicError error, string reason) : Exception(reason)
{
    public QuicError Error { get; } = error;
}
