namespace Evariops.Http.Http3;

/// <summary>Why a stream or a connection ends (RFC 9114, 8.1; RFC 9204, 6).</summary>
internal enum Http3Error
{
    None = 0x100,
    GeneralProtocol = 0x101,
    InternalError = 0x102,
    StreamCreation = 0x103,
    ClosedCriticalStream = 0x104,
    FrameUnexpected = 0x105,
    Frame = 0x106,
    ExcessiveLoad = 0x107,
    Id = 0x108,
    Settings = 0x109,
    MissingSettings = 0x10A,
    RequestRejected = 0x10B,
    RequestCancelled = 0x10C,
    RequestIncomplete = 0x10D,
    Message = 0x10E,
    QpackDecompression = 0x200,
    QpackEncoderStream = 0x201,
    QpackDecoderStream = 0x202,
}

/// <summary>What ends the connection of a client that breaks the protocol.</summary>
internal sealed class Http3Exception(Http3Error error, string reason) : Exception(reason)
{
    public Http3Error Error { get; } = error;
}
