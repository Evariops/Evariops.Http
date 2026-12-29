namespace Evariops.Http.Tls13;

/// <summary>Why a handshake fails, as the client is told (RFC 9846, 6.2). QUIC tells the same numbers in its own way.</summary>
internal enum TlsAlert : byte
{
    UnexpectedMessage = 10,
    HandshakeFailure = 40,
    IllegalParameter = 47,
    DecodeError = 50,
    DecryptError = 51,
    ProtocolVersion = 70,
    MissingExtension = 109,
    UnsupportedExtension = 110,
    NoApplicationProtocol = 120,
}

/// <summary>What ends the handshake of a client that breaks the protocol, or that has nothing in common with the server.</summary>
internal sealed class TlsException(TlsAlert alert, string reason) : Exception(reason)
{
    public TlsAlert Alert { get; } = alert;
}
