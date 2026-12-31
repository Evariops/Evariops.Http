namespace Evariops.Http.Tls;

/// <summary>
/// How a client and the server come to a secret that nobody else has, which is what keeps closed all that they say afterwards. A server says which it takes (<see cref="HttpServerBuilder.UseKeyExchanges"/>), or takes
/// those that are post-quantum: a client gets the best that it has, in the order below, whatever it would rather have, and one that has none of them is refused. How the server signs is another matter, that its certificate says.
/// </summary>
/// <remarks>What is not a choice: TLS is 1.3, and records are protected by AES-256-GCM.</remarks>
[Flags]
public enum TlsKeyExchanges
{
    /// <summary>
    /// ML-KEM at its largest, by itself, which is what the NSA wants (CNSA 2.0). For services that one runs both ends of: no browser has it as it is installed. It needs OpenSSL 3.5, or an up-to-date Windows 11 or
    /// Server 2025.
    /// </summary>
    MLKem1024 = 1,

    /// <summary>
    /// For browsers: X25519 and ML-KEM together, whose secret holds as long as one of the two does. It refuses those from before Chrome and Edge 131, Firefox 132 and Safari 26. It needs what <see cref="MLKem1024"/> does, and
    /// .NET 11.
    /// </summary>
    X25519MLKem768 = 2,

    /// <summary>
    /// For clients that have nothing better, as those built on OpenSSL 3.4 or before. <b>What they say can be recorded today, and read once there is a quantum computer.</b> It needs .NET 11.
    /// </summary>
    X25519 = 4,

    /// <summary>Both that a quantum computer would not open, <see cref="MLKem1024"/> and <see cref="X25519MLKem768"/>: what a server takes unless it is told otherwise.</summary>
    PostQuantum = MLKem1024 | X25519MLKem768,
}

/// <summary>What may be asked of <see cref="TlsKeyExchanges"/>.</summary>
public static class TlsKeyExchangesExtensions
{
    extension(TlsKeyExchanges keyExchanges)
    {
        /// <summary>
        /// Whether this system has all of these: <c>TlsKeyExchanges.X25519MLKem768.IsSupported</c>. A server that is told of one that it has not does not start. That is of the system's cryptography, which .NET goes by; that of
        /// another library says so itself (<see cref="TlsCryptography.Supports"/>).
        /// </summary>
        public bool IsSupported => TlsCryptography.OfSystem.Supports(keyExchanges);
    }
}
