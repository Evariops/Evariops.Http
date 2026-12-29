namespace Evariops.Http.Http2;

internal enum Http2Error : uint
{
    None = 0,
    Protocol = 1,
    InternalError = 2,
    FlowControl = 3,
    StreamClosed = 5,
    FrameSize = 6,
    RefusedStream = 7,
    Cancel = 8,
    Compression = 9,
    EnhanceYourCalm = 11,
}

/// <summary>What ends the whole connection.</summary>
internal sealed class Http2Exception(Http2Error error, string reason) : Exception(reason)
{
    public Http2Error Error { get; } = error;
}
