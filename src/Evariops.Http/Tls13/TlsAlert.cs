namespace Evariops.Http.Tls13;

/// <summary>How a connection ends, as one end tells the other (RFC 9846, 6): all but two are errors. QUIC tells the same numbers in its own way.</summary>
internal enum TlsAlert : byte
{
    CloseNotify = 0,
    UnexpectedMessage = 10,
    BadRecordMac = 20,
    RecordOverflow = 22,
    HandshakeFailure = 40,
    IllegalParameter = 47,
    DecodeError = 50,
    DecryptError = 51,
    ProtocolVersion = 70,
    InternalError = 80,
    UserCanceled = 90,
    MissingExtension = 109,
    UnsupportedExtension = 110,
    NoApplicationProtocol = 120,
}

/// <summary>What ends the connection of a client that breaks the protocol, or that has nothing in common with the server.</summary>
internal sealed class TlsException(TlsAlert alert, string reason) : Exception(reason)
{
    public TlsAlert Alert { get; } = alert;
}
