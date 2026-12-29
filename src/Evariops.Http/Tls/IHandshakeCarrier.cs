namespace Evariops.Http.Tls;

/// <summary>What protects the bytes of a connection, one after the other.</summary>
internal enum TlsLevel
{
    /// <summary>Nothing of a secret: the hellos.</summary>
    Hello,

    /// <summary>The secrets of the handshake.</summary>
    Handshake,

    /// <summary>Those of what the application says.</summary>
    Application,
}

/// <summary>What carries a handshake: the records of TCP, or the packets of QUIC. It is called from inside of <see cref="ServerHandshake.Receive"/>.</summary>
internal interface IHandshakeCarrier
{
    /// <summary>Messages for the client, at a level whose secrets were given before: that of the application too, once the client has finished. They are the carrier's to copy.</summary>
    void Send(TlsLevel level, ReadOnlySpan<byte> messages);

    /// <summary>
    /// The secrets of a level, whose keys are the carrier's to make (<see cref="TlsProfile"/>). What the client says at the level of the application is only to be read once the handshake
    /// is over. They are gone when this returns.
    /// </summary>
    void Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret);
}
