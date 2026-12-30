namespace Evariops.Http.Tls;

/// <summary>Why a handshake came to nothing.</summary>
/// <param name="Name">In one word, for a metric.</param>
/// <param name="Reason">In a sentence of ours: a client chooses none of it but the number of its alert.</param>
internal sealed record TlsRefusal(string Name, string Reason)
{
    /// <summary>The server refused the client.</summary>
    public static TlsRefusal Of(TlsException error) => new(error.Alert switch
    {
        TlsAlert.HandshakeFailure => "handshake_failure",
        TlsAlert.ProtocolVersion => "protocol_version",
        TlsAlert.NoApplicationProtocol => "no_application_protocol",
        TlsAlert.InternalError => "internal_error",
        _ => "protocol_error",
    }, error.Message);

    /// <summary>The client refused the server.</summary>
    public static TlsRefusal ByClient(byte alert) => alert is 0x2a or 0x2b or 0x2c or 0x2d or 0x2e or 0x30
        ? new("certificate", $"The client does not take the certificate of the server (alert {alert}, {alert switch { 0x2a => "bad certificate", 0x2b => "unsupported certificate", 0x2c => "revoked", 0x2d => "expired", 0x2e => "certificate unknown", _ => "unknown authority" }}).")
        : new("client", $"The client gave up (alert {alert}).");
}
